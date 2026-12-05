using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal sealed class AvgScenario
{
    internal const int HeaderSize = 99;
    internal readonly record struct Profile(int CodePage,bool Indexed);
    private readonly byte[] bytes;
    private readonly int start, bookmarks;
    private static readonly int[] Pages=[936,950,932];
    private static readonly byte[][] Open=[[0xa1,0xbe],[0xa1,0x69],[0x81,0x79]];
    private static readonly byte[][] Close=[[0xa1,0xbf],[0xa1,0x6a],[0x81,0x7a]];
    private AvgScenario(byte[] source)
    {
        bytes=source;
        bookmarks=ReadBookmarkCount(source);
        start=HeaderSize+4*bookmarks;
    }
    internal static int ReadBookmarkCount(ReadOnlySpan<byte> source)
    {
        if(source.Length<HeaderSize || !source.StartsWith("TPC32"u8))
            throw new InvalidDataException("未发现完整 TPC32 表头。");
        int count=BinaryPrimitives.ReadInt32LittleEndian(source[24..]);
        if(count<0 || count>(source.Length-HeaderSize)/4)throw new InvalidDataException("TPC32 书签表越界。");
        return count;
    }
    internal static AvgScenario Load(AssetRecord asset,string root,CancellationToken token=default)
    {
        if(asset.State.StartsWith(AvgPack.RetainedPackState,StringComparison.Ordinal))throw new InvalidDataException(asset.State);
        if(!SafeFiles.Within(asset.RawPath,root)||new FileInfo(asset.RawPath).Length>40*1024*1024)throw new InvalidDataException("脚本位置或大小异常。");
        var data=File.ReadAllBytes(asset.RawPath);
        if(!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).Equals(asset.Sha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("脚本已被修改，哈希不一致。");
        return new(asset.ArchiveLayout!=AvgPack.UncompressedPaclLayout && data.AsSpan().StartsWith("PACK"u8)?
            AvgPack.Expand(data,token):data);
    }
    private bool ValidBookmark(int i)=>i+5<bytes.Length && BitConverter.ToUInt32(bytes,i+1)<bookmarks;
    private bool EndOfDisplay(int end)=>end+1<bytes.Length && bytes[end+1] is 1 or 2 or 3 or 0x17 or 0x19 or 0xff;
    internal IEnumerable<(string Name,string Role)> ImageUses()
    {
        // TPC32 layer composition, and two gallery-page command layouts.
        for (int i=start;i+8<bytes.Length;i++) {
            int p; string role;
            if(bytes[i]==0x0b && bytes[i+1]==0x24 && bytes[i+2] is 1 or 2 &&
               bytes[i+3]==0x12 && bytes[i+4]==0x2c && bytes[i+5]==3 && bytes[i+6]==2) {
                p=i+7;role="立绘";
            } else if(bytes[i]==0x59 && bytes[i+1]==1 && bytes[i+2]==0xa4 && bytes[i+3]==6) {
                p=i+4;role="CG";
            } else if(bytes[i]==0x0b && bytes[i+1]==5) {
                p=i+2;role="CG";
            } else continue;
            int end=p;
            while(end<bytes.Length && end-p<80 &&
                (char.IsAsciiLetterOrDigit((char)bytes[end]) || bytes[end]==(byte)'_'))end++;
            if(end==p || end>=bytes.Length || bytes[end]!=0)continue;
            if(p==i+2 && !(end+4<bytes.Length && bytes[end+1]==0x2a && bytes[end+2]==3 && bytes[end+3]==0x6d && bytes[end+4]==1))continue;
            yield return (Encoding.ASCII.GetString(bytes,p,end-p).ToUpperInvariant(),role);
        }
    }
    internal Dictionary<Profile,int> Evidence()
    {
        var votes=new Dictionary<Profile,int>();
        for(int i=start;i+8<bytes.Length;i++){
            if(bytes[i]!=0xff)continue;
            for(int mode=0;mode<2;mode++){
                int at=i+(mode==1?5:1);
                if(mode==1 && !ValidBookmark(i))continue;
                for(int k=0;k<Pages.Length;k++){
                    if(!bytes.AsSpan(at).StartsWith(Open[k]))continue;
                    int end=Array.IndexOf(bytes,(byte)0,at,Math.Min(8193,bytes.Length-at));
                    if(end<at+6 || !EndOfDisplay(end) || bytes.AsSpan(at+2,Math.Min(70,end-at-2)).IndexOf(Close[k])<1)continue;
                    var profile=new Profile(Pages[k],mode==1);votes[profile]=votes.GetValueOrDefault(profile)+1;
                }
            }
        }
        if(votes.Count>0)return votes;
        // Narration-only scenes can still provide multiple independent punctuation/record boundaries.
        var punctuation=new Dictionary<Profile,int>();
        for(int i=start;i+8<bytes.Length;i++){
            if(bytes[i]!=255)continue;
            for(int mode=0;mode<2;mode++){
                if(mode==1&&!ValidBookmark(i))continue;
                int at=i+(mode==1?5:1);
                int end=Array.IndexOf(bytes,(byte)0,at,Math.Min(8193,bytes.Length-at));
                if(end-at<6 || !EndOfDisplay(end) || bytes.AsSpan(at,end-at).IndexOfAnyInRange((byte)0,(byte)31)>=0)continue;
                int page=(bytes[end-2],bytes[end-1]) switch {
                    (0xa1,0xa3) or (0xa3,0xac or 0xbf or 0xa1)=>936,
                    (0xa1,0x43 or 0x41 or 0x48 or 0x49)=>950,
                    (0x81,0x42 or 0x41 or 0x48 or 0x49)=>932,_=>0
                };
                if(page==0)continue;
                var key=new Profile(page,mode==1);punctuation[key]=punctuation.GetValueOrDefault(key)+1;
            }
        }
        var winner=Select(punctuation);
        if(winner.HasValue && punctuation[winner.Value]>=4)votes[winner.Value]=punctuation[winner.Value];
        return votes;
    }
    internal static Profile? Select(Dictionary<Profile,int> votes)
    {
        var pairs=votes.OrderByDescending(x=>x.Value).Take(2).ToArray();
        return pairs.Length>0 && pairs[0].Value>=2 && (pairs.Length==1 || pairs[0].Value>=4L*pairs[1].Value)?pairs[0].Key:null;
    }
    private string? VoiceBefore(int i)
    {
        foreach(int channelWidth in new[]{1,2}){
            int command=i-8-channelWidth;
            if(command<start||bytes[command]!=14||bytes[command+1]!=48||bytes[i-1]!=0)continue;
            int name=command+2,slash=name+channelWidth;
            if(bytes[slash] is not (47 or 92))continue;
            bool valid=true;
            for(int at=name;at<i-1;at++)if(at!=slash&&!char.IsAsciiHexDigit((char)bytes[at]))valid=false;
            if(valid)return Encoding.ASCII.GetString(bytes,name,i-1-name).Replace('\\','/');
        }
        return null;
    }
    internal IEnumerable<DialogueLine> Read(AssetRecord asset,Profile profile,CancellationToken token)
    {
        var encoding=Encoding.GetEncoding(profile.CodePage,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        int continuation=-1;string? carriedVoice=null;string carriedSpeaker="";
        for(int i=start;i+2<bytes.Length;i++){
            if((i&255)==0)token.ThrowIfCancellationRequested();
            if(bytes[i]!=0xff || (profile.Indexed&&!ValidBookmark(i)))continue;
            int at=i+(profile.Indexed?5:1);
            int end=Array.IndexOf(bytes,(byte)0,at,Math.Min(8193,bytes.Length-at));
            string? voice=i==continuation?carriedVoice:VoiceBefore(i);
            if(end<=at || (!EndOfDisplay(end) && !(voice!=null && end+1<bytes.Length && bytes[end+1] is 0x0e or 0x37)) ||
                bytes.AsSpan(at,end-at).IndexOfAnyInRange((byte)0,(byte)31)>=0)continue;
            string raw;
            try{raw=encoding.GetString(bytes,at,end-at);}catch(DecoderFallbackException){continue;}
            if(!raw.Any(c=>c>=0x3000) && voice==null && !(i>start && bytes[i-1]==1))continue;
            string speaker=i==continuation?carriedSpeaker:"",text=raw;
            if(raw.StartsWith('【') && raw.IndexOf('】') is >1 and <40){
                int cut=raw.IndexOf('】');speaker=raw[1..cut];text=raw[(cut+1)..];
                if(profile.CodePage==936 && speaker==encoding.GetString([0x81,0x96,0x82,0x60]))speaker="＊Ａ";
            }
            if(string.IsNullOrWhiteSpace(text)){
                if((speaker.Length>0 || voice!=null) && end+1<bytes.Length && bytes[end+1]==0xff){continuation=end+1;carriedVoice=voice;carriedSpeaker=speaker;}
                i=end;continue;
            }
            yield return new(){Id=asset.Id+"@"+i,Original=text,Speaker=speaker,RawText=raw,ScriptOffset=i,SourceScript=asset.Id,
                SourceScope=profile.Indexed?"TPC32 带书签":"TPC32 直接文本",Kind=speaker.Length==0?"script-text":"dialogue",
                VoiceName=voice??"",VoiceStatus=voice==null?"no-direct-reference":"unresolved-reference"};
            i=end;
        }
    }
}
