using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class GameAudioPorts
{
    internal const int Limit=128*1024*1024;
    internal sealed record Layout(string Tag,string Extension,long Offset,int Bytes,int Channels=0,int Rate=0,int Bits=0,byte Xor=0);
    private static readonly Dictionary<string,string> Owners = new() {
        ["WAV"]="GameRes|GameRes.WaveAudio",
        ["OGG"]="ArcFormats|GameRes.Formats.OggAudio",
        ["MP3"]="ArcFormats|GameRes.Formats.Mp3Audio",
        ["AOG"]="ArcFormats|GameRes.Formats.Aoi.AogAudio",
        ["AOG/SYS3"]="ArcFormats|GameRes.Formats.Eushully.AogAudio",
        ["EOG"]="ArcFormats|GameRes.Formats.Crowd.EogAudio",
        ["IKM"]="ArcFormats|GameRes.Formats.MicroVision.IkmAudio",
        ["OGGPAK"]="ArcFormats|GameRes.Formats.Key.OggPakAudio",
        ["OGV"]="ArcFormats|GameRes.Formats.ShiinaRio.OgvAudio",
        ["OWP"]="ArcFormats|GameRes.Formats.RealLive.OwpAudio",
        ["BGM/SOFTPAL"]="ArcFormats|GameRes.Formats.Softpal.BgmAudio",
        ["BGM/HARVEST"]="ArcLegacy|GameRes.Formats.MyHarvest.BgmAudio",
        ["ESD"]="ArcFormats|GameRes.Formats.Tama.EsdAudio",
        ["STR"]="ArcLegacy|GameRes.Formats.UMeSoft.WstrAudio",
        ["KWF"]="ArcLegacy|GameRes.Formats.Dice.KwfAudio",
        ["WPN"]="ArcFormats|GameRes.Formats.WildBug.WpnAudio",
        ["PCM"]="ArcFormats|GameRes.Formats.Circus.PcmAudio",
        ["SED/HARVEST"]="ArcLegacy|GameRes.Formats.MyHarvest.SedAudio",
        ["WAV/BROWNIE"]="ArcLegacy|GameRes.Formats.Brownie.WavAudio",
        ["WRG"]="ArcLegacy|GameRes.Formats.Regrips.WrgAudio",
        ["WHC"]="ArcFormats|GameRes.Formats.Basil.WhcAudio",
        ["NSF"]="ArcLegacy|GameRes.Formats.Pan.NsfAudio",
        ["PCM/ICE"]="ArcFormats|GameRes.Formats.Ice.IceAudio",
        ["KOG"]="ArcFormats|GameRes.Formats.Sviu.KogAudio",
        ["VZY"]="ArcFormats|GameRes.Formats.BeF.VzyAudio",
        ["CMB/PCM"]="ArcLegacy|GameRes.Formats.PineSoft.CmbAudio",
        ["P16"]="ArcFormats|GameRes.Formats.Leaf.P16Audio",
        ["MUW"]="ArcLegacy|GameRes.Formats.Artel.MuwAudio",
    };
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Owners;
    internal static string? Owner(string tag)=>Owners.GetValueOrDefault(tag);
    private static bool Has(ReadOnlySpan<byte> data,int at,ReadOnlySpan<byte> signature)=>
        at>=0 && at<=data.Length && data[at..].StartsWith(signature);
    internal static string? Candidate(ReadOnlySpan<byte> h,string ext,long length)
    {
        if(Has(h,0,"RIFF"u8))return Has(h,8,"PCMWFMT "u8)?"MUW":Has(h,8,"WAVE"u8)?"WAV":null;
        if(Has(h,0,"OggS"u8) && Has(h,28,"\x01vorbis"u8))return "OGG";
        if(Has(h,0,"AoiOgg"u8))return "AOG";
        if(Has(h,0,"AOGG"u8))return "AOG/SYS3";
        if(Has(h,0,"CRM\0"u8))return "EOG";
        if(Has(h,0,"IKM\0"u8))return "IKM";
        if(Has(h,0,"OGGPAK"u8))return "OGGPAK";
        if(Has(h,0,"OGV\0"u8))return "OGV";
        if(Has(h,0,"v^^j"u8))return "OWP";
        if(Has(h,0,"BGM "u8))return "BGM/SOFTPAL";
        if(Has(h,0,"BGM0"u8))return "BGM/HARVEST";
        if(Has(h,0,"ESD "u8))return "ESD";
        if(Has(h,0,"WSTR"u8))return "STR";
        if(Has(h,0,"KWF0"u8))return "KWF";
        if(Has(h,0,"WBD\x1aWAV"u8))return "WPN";
        if(Has(h,0,"XPCM"u8))return "PCM";
        if(Has(h,0,"SE"u8) && Has(h,18,"da"u8))return "SED/HARVEST";
        if(Has(h,0,"g#tX"u8))return "WAV/BROWNIE";
        if(h.Length>=12 && BinaryPrimitives.ReadUInt32LittleEndian(h)==0xb9b9b6ad)return "WRG";
        if(h.Length>=24 && h[0]==1 && h[1]==0 && h[3]==0 && h[2] is 1 or 2){
            if(ext==".whc")return "WHC";
            if(ext==".nsf")return "NSF";
            if(h[16]==0 && h[17]==0 && BinaryPrimitives.ReadUInt32LittleEndian(h[18..])+22L==length)return "PCM/ICE";
        }
        if(ext==".kog" && Has(h,0,"\0\0\0\0"u8))return "KOG";
        if(Has(h,0,"\0\0\0\0"u8) && Has(h,8,"\0\0\0\0\0\0\0\0"u8) && h.Length>=18 &&
            BinaryPrimitives.ReadUInt32LittleEndian(h[4..])+8L==length)return "VZY";
        if(h.Length>=24 && h[8]==1 && h[9]==0 && BinaryPrimitives.ReadUInt32LittleEndian(h)+8L+
            BinaryPrimitives.ReadUInt32LittleEndian(h[4..])==length)return "CMB/PCM";
        if(ext==".p16")return "P16";
        if(ext==".mp3" && (Has(h,0,"ID3"u8) || h.Length>=4 && h[0]==255 && (h[1]&0xe6)==0xe2))return "MP3";
        return null;
    }
    private static void Require(bool ok){if(!ok)throw new InvalidDataException("音频封装、流边界或编码参数未通过校验");}
    internal static Layout Inspect(Stream file,string tag)
    {
        Require(file.Length>0 && file.Length<=Limit);
        var h=new byte[(int)Math.Min(96,file.Length)];file.Position=0;file.ReadExactly(h);
        int U16(int at){Require(at>=0 && at+2<=h.Length);return BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(at));}
        int U32(int at){Require(at>=0 && at+4<=h.Length);return checked((int)BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(at)));}
        int Rest(long at)=>checked((int)(file.Length-at));
        byte[] At(long at,int size){Require(at>=0 && size>=0 && at+size<=file.Length);file.Position=at;var b=new byte[size];file.ReadExactly(b);return b;}
        Layout Pcm(long pos,int bytes,int channels,int rate,int bits){
            Require(channels is >=1 and <=8 && rate is >=1000 and <=384000 && bits is 8 or 16 or 24 or 32 &&
                pos>=0 && bytes>0 && bytes<=file.Length-pos && bytes%(channels*(bits/8))==0);
            return new(tag,".wav",pos,bytes,channels,rate,bits);
        }
        Layout Fmt(long fmt,long pos,int bytes){
            var b=At(fmt,16);int c=BitConverter.ToUInt16(b,2),r=BitConverter.ToInt32(b,4),bits=BitConverter.ToUInt16(b,14);
            Require(BitConverter.ToUInt16(b)==1 && BitConverter.ToUInt16(b,12)==c*(bits/8) &&
                BitConverter.ToUInt32(b,8)==(long)r*c*(bits/8));
            return Pcm(pos,bytes,c,r,bits);
        }
        Layout Vorbis(int pos,int bytes,byte xor=0){
            Require(bytes>=58 && pos>=0 && bytes<=file.Length-pos);
            var prefix=At(pos,35);
            for(int i=0;i<prefix.Length;i++)prefix[i]^=xor;
            Require(Has(prefix,0,"OggS\0\x02"u8) && Has(prefix,28,"\x01vorbis"u8));
            return new(tag,".ogg",pos,bytes,Xor:xor);
        }
        int cursor;
        switch(tag){
        case "AOG": cursor=Has(h,44,"OggS"u8)?44:Has(h,12,"Decode"u8)?56:-1;return Vorbis(cursor,Rest(cursor));
        case "AOG/SYS3": return Vorbis(20,Rest(20));
        case "EOG": return Vorbis(8,Rest(8));
        case "IKM": cursor=Rest(U32(36));Require(cursor>=64);return Vorbis(cursor,Rest(cursor));
        case "OGGPAK":return Vorbis(15,U32(11));
        case "KOG":cursor=U32(4);Require(cursor>=8);return Vorbis(cursor,Rest(cursor));
        case "OGV":Require(Has(h,12,"fmt "u8));cursor=checked(20+U32(16));Require(Has(At(cursor,8),0,"data"u8));return Vorbis(cursor+8,Rest(cursor+8));
        case "OWP":return Vorbis(0,Rest(0),0x39);
        case "OGG":return Vorbis(0,Rest(0));
        case "BGM/SOFTPAL":return Vorbis(12,Rest(12));
        case "P16":return Pcm(0,Rest(0),1,44100,16);
        case "STR":return Pcm(32,Rest(32),U16(4),U32(8),U16(6));
        case "ESD":return Pcm(32,Rest(32),U16(16),U32(8),U16(12));
        case "WHC":return Fmt(0,18,Rest(18));
        case "NSF":return Fmt(0,16,Rest(16));
        case "PCM/ICE":return Fmt(0,22,U32(18));
        case "CMB/PCM":cursor=checked(8+U32(4));Require(cursor>=24);return Fmt(8,cursor,U32(0));
        case "BGM/HARVEST":Require(Has(h,20,"dar\0"u8));return Fmt(4,28,U32(24));
        case "SED/HARVEST":return Fmt(2,24,U32(20));
        case "KWF":Require(U32(4)==3);return Fmt(40,64,Rest(64));
        case "WPN":Require(U32(8)>=2 && U32(20)>=16 && U32(16)>=36 && U32(28)>=(long)U32(16)+U32(20));return Fmt(U32(16),U32(28),U32(32));
        case "PCM":Require(U32(4)>0);if(h.Length>=16 && h[8]==5)return Vorbis(16,U32(12));Require(h.Length>=28 && h[8]==0);return Fmt(12,28,U32(4));
        case "MP3":return new(tag,".mp3",0,Rest(0));
        }
        // WAVE variants share a chunk map. Restore only the format-specific header bytes before interpretation.
        byte mask=tag=="WRG"?(byte)255:(byte)0;
        byte[] Chunk(long at,int n){
            byte[] b=At(at,n);
            for(int i=0;i<n;i++){
                long pos=i+at;
                if(tag=="WAV/BROWNIE" && pos<16)b[i]=pos<4?"RIFF"u8[(int)pos]:(byte)(b[i]^0x5c);
                else if(tag=="VZY" && pos<16 && (pos<4 || pos>=8))b[i]=pos<4?"RIFF"u8[(int)pos]:"WAVEfmt "u8[(int)pos-8];
                else b[i]^=mask;
            }
            return b;
        }
        byte[] top=Chunk(0,12);bool muw=tag=="MUW";
        Require(Has(top,0,"RIFF"u8) && (muw?Has(top,8,"PCMW"u8):Has(top,8,"WAVE"u8)) &&
            BitConverter.ToUInt32(top,4)+8L==file.Length);
        byte[]? fmtData=null;int body=-1,bodySize=0;
        for(long at=12;at<file.Length;){
            byte[] row=Chunk(at,8);int n=checked((int)BitConverter.ToUInt32(row,4));
            long start=at+8,end=start+n;Require(end<=file.Length);
            if(Has(row,0,muw?"FMT "u8:"fmt "u8)){Require(fmtData==null && n>=16);fmtData=Chunk(start,16);}
            if(Has(row,0,"data"u8)){Require(body==-1 && n>0);body=checked((int)start);bodySize=n;}
            at=end+(end<file.Length?n%2:0);
        }
        Require(fmtData!=null && body>=0);
        byte[] fmt=fmtData!;int codec=BitConverter.ToUInt16(fmt),channels=BitConverter.ToUInt16(fmt,2),rate=BitConverter.ToInt32(fmt,4);
        if(tag=="WAV" && codec==0x55){
            Require(channels is 1 or 2 && rate is >=8000 and <=48000 && bodySize>=4);
            return new(tag,".mp3",body,bodySize);
        }
        if(tag=="WAV" && codec is 0x674f or 0x676f or 0x6770 or 0x6771)return Vorbis(body,bodySize) with {Tag="OGG"};
        int bits=BitConverter.ToUInt16(fmt,14);
        Require(codec==1 && BitConverter.ToUInt16(fmt,12)==channels*(bits/8) && BitConverter.ToUInt32(fmt,8)==(long)rate*channels*(bits/8));
        return Pcm(body,bodySize,channels,rate,bits) with {Xor=mask};
    }

    internal static byte[] Decode(Stream file,Layout layout,CancellationToken token)
    {
        file.Position=layout.Offset;var bytes=new byte[layout.Bytes];file.ReadExactly(bytes);
        if(layout.Xor!=0)for(int i=0;i<bytes.Length;i++)bytes[i]^=layout.Xor;
        token.ThrowIfCancellationRequested();
        if(layout.Extension==".ogg"){
            Require(BurikoArchive.VorbisPages(bytes,token));return bytes;
        }
        if(layout.Extension==".mp3"){
            Require(MpegAudioFrames.Valid(bytes,token));return bytes;
        }
        return MakeWave(bytes,layout.Channels,layout.Rate,layout.Bits);
    }
    internal static byte[] MakeWave(ReadOnlySpan<byte> bytes,int channels,int rate,int bits)
    {
        int pad=bytes.Length&1;
        using var memory=new MemoryStream(44+bytes.Length+pad);
        using var writer=new BinaryWriter(memory);
        writer.Write("RIFF"u8);writer.Write(bytes.Length+36+pad);writer.Write("WAVEfmt "u8);writer.Write(16);
        int align=channels*(bits/8);
        writer.Write((short)1);writer.Write((short)channels);writer.Write(rate);writer.Write(rate*align);
        writer.Write((short)align);writer.Write((short)bits);writer.Write("data"u8);writer.Write(bytes.Length);writer.Write(bytes);
        if(pad==1)writer.Write((byte)0);
        return memory.ToArray();
    }
}
