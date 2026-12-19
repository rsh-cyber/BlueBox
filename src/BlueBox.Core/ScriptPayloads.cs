using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class ScriptPayloads
{
    private const int Limit=32*1024*1024;
    private static readonly Dictionary<string,string> Owners=new(){
        ["QDO"]="ArcLegacy|GameRes.Formats.RedZone.QdoOpener",
        ["ISD"]="ArcFormats|GameRes.Formats.Ice.IsdScript",
        ["NScripter"]="ArcFormats|GameRes.Formats.NScripter.NSOpener",
        ["DSM/UTAGE"]="ArcFormats|GameRes.Formats.NScripter.DsmConverter",
        ["SCR/AMI"]="ArcFormats|GameRes.Formats.Amaterasu.ScrFormat",
        ["DAT/ANIM"]="ArcFormats|GameRes.Formats.Crowd.AnimScriptFormat",
        ["GSC"]="ArcFormats|GameRes.Formats.Liar.GscFormat",
        ["PACTEX"]="ArcFormats|GameRes.Formats.AliceSoft.ExScriptFormat",
        ["SCX/elf"]="ArcFormats|GameRes.Formats.Liar.ScxFormat"
    };
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Owners;
    internal static string? Owner(string tag)=>Owners.GetValueOrDefault(tag);
    private static readonly Encoding Japanese=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal static string? Candidate(ReadOnlySpan<byte> h,string name,long length=0){
        string leaf=Path.GetFileName(name);
        if(h.StartsWith("QDO_SHO"u8))return "QDO";
        if(h.StartsWith("TPW\x01"u8))return "ISD";
        if(h.StartsWith("SCR\0"u8))return "SCR/AMI";
        string extension=Path.GetExtension(leaf).ToLowerInvariant();
        if(extension==".dat" && CrowdAnimScript.HasHeader(h,length==0?h.Length:length))return "DAT/ANIM";
        if(extension is ".ex" or ".pactex" && ExDataOffset(h)!=0)return "PACTEX";
        if(extension==".scx" && h.Length>=68 && h.StartsWith("scx\0"u8))return "SCX/elf";
        if(extension==".gsc" && HasGscHeader(h,length))return "GSC";
        if(leaf.Equals("nscript.dat",StringComparison.OrdinalIgnoreCase))return "NScripter";
        if(leaf.Equals("data.dsm",StringComparison.OrdinalIgnoreCase))return "DSM/UTAGE";
        return null;
    }
    internal sealed record Output(byte[] Data,string Extension);
    private static void Check(bool ok){if(!ok)throw new InvalidDataException("脚本目录、指令或数据边界不成立");}
    internal static Output Decode(string file,string name,string tag,CancellationToken token){
        using var stream=File.OpenRead(file);Check(stream.Length is >0 and <=Limit);
        byte[] src=new byte[(int)stream.Length];stream.ReadExactly(src);Check(Candidate(src,name)==tag);
        token.ThrowIfCancellationRequested();
        switch(tag){
        case "QDO":
            Check(src.Length>=14 && src[12]<=1);
            if(src[12]!=0){
                for(int i=14;i<src.Length;i++)src[i]=unchecked((byte)(12-src[i]));
                src[12]=0;
            }
            return new(src,".qdo");
        case "ISD":
            var body=LegacyCompression.Tpw(src,token,Limit);
            Check(!LegacyCompression.TpwBitmap(body));
            return new(body,".bin");
        case "SCR/AMI":return Strings(src,token);
        case "DAT/ANIM":return new(Encoding.UTF8.GetBytes(CrowdAnimScript.Decode(src,token)),".txt");
        case "GSC":return LiarStrings(src,token);
        case "PACTEX":return ReadAliceEx(src,token);
        case "SCX/elf":return ReadElfScx(src,token);
        case "NScripter":
            for(int i=0;i<src.Length;i++)src[i]^=0x84;
            var lines=Japanese.GetString(src).Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
            Check(lines.Contains("*define",StringComparer.OrdinalIgnoreCase) && lines.Contains("*start",StringComparer.OrdinalIgnoreCase) &&
                lines.Any(l=>l.Equals("game",StringComparison.OrdinalIgnoreCase)) && src.AsSpan().IndexOf((byte)0)<0);
            return new(src,".txt");
        case "DSM/UTAGE":
            try{
                var bytes=Convert.FromBase64String(Utf8.GetString(src).TrimStart('\uFEFF'));
                Check(bytes.Length>=16 && bytes.Length%16==0);
                using var aes=Aes.Create();
                byte[] material=Rfc2898DeriveBytes.Pbkdf2("pass","saltは必ず8バイト以上"u8,1000,HashAlgorithmName.SHA1,48);
                aes.Key=material[..32];
                byte[] plain=aes.DecryptCbc(bytes,material.AsSpan(32),PaddingMode.PKCS7);
                Check(plain.Length>0);
                try{
                    string content=Utf8.GetString(plain);
                    if(content.All(c=>!char.IsControl(c)||c is '\t' or '\r' or '\n'))return new(plain,".txt");
                }catch(DecoderFallbackException){}
                return new(plain,".bin");
            }catch(Exception e) when(e is CryptographicException or FormatException or DecoderFallbackException){
                throw new InvalidDataException("DSM 文本编码、密文块或填充无效",e);
            }
        default:throw new InvalidDataException("未知脚本类型");
        }
    }
    private static Output Strings(byte[] b,CancellationToken token){
        Check(b.Length>=12);
        uint type=BitConverter.ToUInt32(b,4),count=BitConverter.ToUInt32(b,8);
        long end=12L+12L*count;Check(count is >0 and <=200000 && end<=b.Length);
        var rows=new List<object>();long total=0;
        for(int i=0;i<count;i++){
            token.ThrowIfCancellationRequested();int at=12+12*i;
            uint pos=BitConverter.ToUInt32(b,at),len=BitConverter.ToUInt32(b,at+4),id=BitConverter.ToUInt32(b,at+8);
            total+=len;Check(pos>=end && pos<b.Length && len<=b.Length-(long)pos && total<=Limit);
            rows.Add(new{slot=i,id,text=Japanese.GetString(b,(int)pos,(int)len)});
        }
        return new(JsonSerializer.SerializeToUtf8Bytes(new{type,rows},DataJson.LineOptions),".json");
    }
    private static bool HasGscHeader(ReadOnlySpan<byte> source, long length)
    {
        if(source.Length<20)return false;
        int fileSize=BinaryPrimitives.ReadInt32LittleEndian(source);
        int header=BinaryPrimitives.ReadInt32LittleEndian(source[4..]);
        int code=BinaryPrimitives.ReadInt32LittleEndian(source[8..]);
        int index=BinaryPrimitives.ReadInt32LittleEndian(source[12..]);
        int text=BinaryPrimitives.ReadInt32LittleEndian(source[16..]);
        return fileSize is >0 and <=Limit && (length==0 || fileSize==length) && header is >=20 and <=256 &&
            code>=0 && index is >=4 and <=800000 && index%4==0 && text>0 &&
            (long)header+code+index+text<=fileSize;
    }

    private static Output LiarStrings(byte[] source,CancellationToken token)
    {
        int headerSize=BitConverter.ToInt32(source,4);
        int codeSize=BitConverter.ToInt32(source,8),indexSize=BitConverter.ToInt32(source,12),textSize=BitConverter.ToInt32(source,16);
        long textAt=(long)headerSize+codeSize+indexSize;
        Check(HasGscHeader(source,source.Length));
        int indexAt=headerSize+codeSize;
        var rows=new List<object>(indexSize/4);
        var strings=new Dictionary<int,(string Text,int Bytes)>();
        long total=0;
        for(int i=0;i<indexSize/4;i++)
        {
            token.ThrowIfCancellationRequested();
            int offset=BitConverter.ToInt32(source,indexAt+4*i);
            Check(offset>=0 && offset<textSize);
            if(!strings.TryGetValue(offset,out var entry))
            {
                var raw=source.AsSpan((int)textAt+offset,textSize-offset);
                int end=raw.IndexOf((byte)0);
                Check(end>=0);
                entry=(Japanese.GetString(raw[..end]),end);
                strings.Add(offset,entry);
            }
            total+=entry.Bytes;
            Check(total<=Limit);
            rows.Add(new{slot=i,id=i,offset,text=entry.Text});
        }
        return new(JsonSerializer.SerializeToUtf8Bytes(new {
            headerSize,codeSize,indexSize,textSize,footerSize=source.Length-textAt-textSize,rows
        },DataJson.LineOptions),".json");
    }

    internal static IEnumerable<ResourceSlice> Read(string file,string tag,CancellationToken token){
        string name=Path.GetFileName(file);Decode(file,name,tag,token);
        yield return new(file,name,0,new FileInfo(file).Length,null,tag){OriginalName=name,ArchiveIndex=0};
    }
    internal static void Publish(AssetRecord asset,string root,string tag,CancellationToken token){
        var decoded=Decode(asset.RawPath,asset.OriginalName??asset.Name,tag,token);
        string path=SafeFiles.Child(Path.Combine(root,"脚本解码"),asset.Id+decoded.Extension);
        asset.PreviewSha256=SafeFiles.WriteNew(path,decoded.Data);asset.PreviewPath=path;asset.PreviewByteLength=decoded.Data.Length;
        asset.PayloadReader=Owner(tag);asset.Kind="script";asset.Category="脚本与配置";asset.State=tag+" 脚本载荷已核验";
    }
}
