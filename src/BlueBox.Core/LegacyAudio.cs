using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private static readonly Dictionary<string,string> Owners = new(StringComparer.Ordinal) {
        ["PCM/AGS"]="ArcFormats|GameRes.Formats.Ags.PcmAudio",
        ["EPG/AUDIO"]="ArcFormats|GameRes.Formats.Softpal.EpegAudio",
        ["DWV"]="ArcFormats|GameRes.Formats.SysD.DwvAudio",
        ["WAV/TMR-HIRO"]="ArcFormats|GameRes.Formats.TmrHiro.TmrHiroAudio",
        ["PX/cTRK"]="ArcFormats|GameRes.Formats.Ivory.PxAudio",
        ["OGG/NNNN"]="ArcFormats|GameRes.Formats.Mokopro.NNNNOggAudio",
        ["VOI"]="ArcFormats|GameRes.Formats.Slg.VoiAudio",
        ["VMD"]="ArcFormats|GameRes.Formats.C4.VmdAudio",
        ["MRG"]="ArcLegacy|GameRes.Formats.Regrips.MrgAudio",
        ["EDIM"]="ArcFormats|GameRes.Formats.Selen.EdimAudio",
        ["OPUS"]="ArcExtra|GameRes.Formats.Opus.OpusAudio",
        ["WMA"]="ArcFormats|GameRes.Formats.WmaAudio",
        ["WAZ"]="ArcLegacy|GameRes.Formats.AnotherRoom.WazAudio",
        ["PMW"]="ArcFormats|GameRes.Formats.ScenePlayer.PmwAudio",
        ["CWV"]="ArcLegacy|GameRes.Formats.Uncanny.CwvAudio",
        ["WAV/AGS32I"]="ArcLegacy|GameRes.Formats.Ags32i.AgsAudio",
        ["WAV/0"]="ArcLegacy|GameRes.Formats.Pisckiss.Audio1",
        ["PWV"]="ArcLegacy|GameRes.Formats.Mermaid.PwvAudio",
        ["WAV/IKE"]="ArcLegacy|GameRes.Formats.UMeSoft.IkeAudio",
        ["MSF"]="ArcLegacy|GameRes.Formats.Unknown.MsfAudio",
        ["EZS"]="ArcLegacy|GameRes.Formats.BRoom.EzsAudio",
        ["WAV/CSWARE"]="ArcFormats|GameRes.Formats.CsWare.WavAudio",
        ["VOC"]="ArcFormats|GameRes.Formats.Creative.VocAudio",
        ["Macromedia.SND"]="ArcFormats|GameRes.Formats.Macromedia.SndAudio",
        ["WWA"]="ArcFormats|GameRes.Formats.WildBug.WwaAudio",
        ["WST"]="ArcFormats|GameRes.Formats.BaseUnit.WstAudio",
        ["WAF"]="ArcFormats|GameRes.Formats.Kid.WafAudio",
        ["WA1"]="ArcFormats|GameRes.Formats.Ffa.Wa1Audio",
        ["WA2"]="ArcFormats|GameRes.Formats.Ffa.Wa2Audio",
        ["WAV/PW"]="ArcFormats|GameRes.Formats.BellDa.PwAudio",
        ["PCM/KAAS"]="ArcFormats|GameRes.Formats.KAAS.KaasAudio",
        ["WV1"]="ArcLegacy|GameRes.Formats.Aaru.Wv1Audio",
        ["WV5"]="ArcFormats|GameRes.Formats.Maika.Wv5Audio",
        ["ADP"]="ArcFormats|GameRes.Formats.Abogado.AdpAudio",
        ["ADP/HYPATIA"]="ArcFormats|GameRes.Formats.Hypatia.AdpAudio",
        ["ADP/CROSSNET"]="ArcLegacy|GameRes.Formats.CrossNet.AdpAudio",
        ["WAPE"]="ArcFormats|GameRes.Formats.TechnoBrain.WapeAudio",
        ["WAY"]="ArcFormats|GameRes.Formats.Marble.WadyAudio",
        ["ADX"]="ArcFormats|GameRes.Formats.Cri.AdxAudio",
        ["RHA"]="ArcFormats|GameRes.Formats.Rugp.RhaAudio",
        ["ADP4"]="ArcFormats|GameRes.Formats.GameSystem.Adp4Audio",
        ["G/Leaf"]="ArcFormats|GameRes.Formats.Leaf.GAudio",
        ["OGG/TINK"]="ArcFormats|GameRes.Formats.Cyberworks.TinkAudio",
        ["HCA"]="ArcFormats|GameRes.Formats.Cri.HcaAudio",
        ["FSB5"]="ArcFormats|GameRes.Formats.Fmod.Fsb5Audio",
        ["RPGMVO"]="ArcExtra|GameRes.Formats.RPGMaker.RpgmvoAudio",
        ["MV"]="ArcFormats|GameRes.Formats.Purple.MvAudio",
        ["MV2"]="ArcFormats|GameRes.Formats.Purple.Mv2Audio",
        ["PAD"]="ArcFormats|GameRes.Formats.ShiinaRio.PadAudio",
        ["VOC/UK2"]="ArcLegacy|GameRes.Formats.AyPio.VocAudio",
        ["VWF"]="ArcFormats|GameRes.Formats.Cadath.VwfAudio",
        ["W/Leaf"]="ArcFormats|GameRes.Formats.Leaf.WAudio",
        ["WV3"]="ArcLegacy|GameRes.Formats.Eve.Wv3Audio",
        [MebiusTag]="ArcFormats|GameRes.Formats.Mebius.KoeAudio",
        ["MIO"]="ArcFormats|GameRes.Formats.Entis.MioAudio",
        ["FCD"]="ArcFormats|GameRes.Formats.Anchor.FcdAudio",
        [VnMakerFiles.Mp3Tag]="ArcFormats|GameRes.Formats.VnMaker.AudioMP3",
        [VnMakerFiles.OggTag]="ArcFormats|GameRes.Formats.VnMaker.AudioOGG",
    };
    internal static IEnumerable<KeyValuePair<string,string>> Readers => Owners;
    internal static string? Owner(string key) => Owners.GetValueOrDefault(key);
    internal static string Tag(string key) => key == "Macromedia.SND" ? "SND" : key;
    internal sealed record Output(byte[] Data, string Extension, bool Original = false);

    private static bool At(ReadOnlySpan<byte> b,int at,ReadOnlySpan<byte> value) =>
        at>=0 && at<=b.Length && b[at..].StartsWith(value);
    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException("音频头、样本范围或解码结构未通过核验");
    }

    internal static string? Candidate(ReadOnlySpan<byte> h, string extension, long length)
    {
        if (h.Length<8 || length>GameAudioPorts.Limit) return null;
        if (IsEpegAudio(h,length)) return "EPG/AUDIO";
        if (MebiusHeader(h,extension,length)) return MebiusTag;
        if (EntisHeader(h)) return "MIO";
        if (At(h,0,"FCD\0"u8)) return "FCD";
        if (extension==".ogg" && VnMakerFiles.Matches(h,"OggS\0\x02"u8)) return VnMakerFiles.OggTag;
        if (extension==".mp3" && VnMakerFiles.LooksLikeMpeg(h,length)) return VnMakerFiles.Mp3Tag;
        if (At(h,0,"WAV"u8) && h[3] is 4 or 5 or 6 or 7 or 10 or 11) return "PCM/AGS";
        if (At(h,0,"DW"u8) && U32(h,4)==length) return "DWV";
        if (At(h,0,"cTRK"u8) || At(h,0,"fPX "u8) && U32(h,4)!=length && At(h,8,"cTRK"u8)) return "PX/cTRK";
        if (At(h,0,"NNNN"u8) && extension!=".dat") return "OGG/NNNN";
        if (At(h,0,"Creative Voice File\x1a"u8)) return "VOC";
        if (At(h,0,"WV1.0\0"u8)) return "WV1";
        if (At(h,0,"WV5A"u8)) return "WV5";
        if (At(h,0,"WADY"u8)) return "WAY";
        if (At(h,0,"APCM"u8) && At(h,8,"WAVEfmt "u8)) return "WA2";
        if (At(h,0,"ADP1"u8)) return "ADP/HYPATIA";
        if (At(h,0,"MSF "u8)) return "MSF";
        if (At(h,0,"PW10"u8)) return "WAV/PW";
        if (At(h,0,"WST2"u8)) return "WST";
        if (At(h,0,"WAF\0"u8)) return "WAF";
        if (At(h,0,"WPX\x1a"u8) && At(h,4,"WAV"u8)) return "WWA";
        if (h.Length>=47 && At(h,0,"OggS\0\x02"u8) && h[26]==1 && h[27]>=19 && At(h,28,"OpusHead"u8)) return "OPUS";
        if (At(h,0,"RIFF"u8) && At(h,8,"WAVEfmt "u8) && h.Length>22)
        {
            if (U16(h,20)==0xff01) return "WAV/CSWARE";
            if (extension==".adp" && U16(h,20)==0xffff) return "ADP/CROSSNET";
        }
        if (At(h,0,"RIFF"u8) && At(h,8,"WAPEfmt "u8)) return "WAPE";
        if (U32(h,0)==0xa06f8bf7) return "CWV";
        if (U32(h,0)==0x66424047 || extension==".ags" && CheckAgsHeader(h)) return "WAV/AGS32I";
        if (U32(h,0)==0x464952ff && h[4]=='F') return "WAZ";
        if (U32(h,0) is 0x40010000 or 0x64010000) return "EDIM";
        if (extension==".pwv" && At(h,0,"\0RIF"u8) && At(h,9,"WAVE"u8)) return "PWV";
        if (extension==".pmw" && (h[0]^0x21)==0x78) return "PMW";
        if (h.Length>=19 && At(h,2,"ike"u8) && At(h,15,"RIFF"u8)) return "WAV/IKE";
        if (h.Length>=16 && U16(h,4)==0x800 && U32(h,12)==0x84be2329 && U32(h,0)+16L==length) return "PCM/KAAS";
        if (h.Length>=9 && h[0]==0x44 && h[4]==0 && U32(h,5)+9L==length) return "WAV/TMR-HIRO";
        if ((h[0]&0x42)!=0 && CheckPisckissHeader(h)) return "WAV/0";
        if (extension==".wa1" && (U32(h,0)+8L==length || At(h,4,"RIFF"u8))) return "WA1";
        if (extension==".ezs" && h.Length>=27 && U32(h,0)<=length) return "EZS";
        if (extension==".snd" && U16(h,0)==0x200 && U16(h,6)==0x5180) return "Macromedia.SND";
        if (extension==".adp" && length>=196 && h.Length>=6 && U32(h,0) is >=8000 and <=96000 && U16(h,4) is 1 or 2) return "ADP";
        if (extension==".rha" && ((B16(h,0)&0x10f)==4 || B16(h,0)==0x10b)) return "RHA";
        if (extension==".adx" && B16(h,0)==0x8000 && B16(h,2)>=16 && At(h,4,"\x03\x12\x04"u8)) return "ADX";
        if (extension==".vmd" && MpegPrefix(h,0xe5)) return "VMD";
        if (extension==".mrg" && MpegPrefix(h,255)) return "MRG";
        if (extension==".voi" && h.Length>=31 && h[30]>0) return "VOI";
        if (extension==".wma" && At(h,0,AsfHeader)) return "WMA";
        return AdditionalCandidate(h,extension,length);
    }

    private static bool MpegPrefix(ReadOnlySpan<byte> h, int mask) =>
        (h[0]^mask)==255 && ((h[1]^mask)&0xe6)==0xe2 && ((h[2]^mask)&0xf0)!=0xf0;
    private static uint U32(ReadOnlySpan<byte> b,int at)
    {
        Require(at>=0 && at<=b.Length-4); return BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    }
    private static int I32(ReadOnlySpan<byte> b,int at) => checked((int)U32(b,at));
    private static int U16(ReadOnlySpan<byte> b,int at)
    {
        Require(at>=0 && at<=b.Length-2); return BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    }
    private static int B16(ReadOnlySpan<byte> b,int at)
    {
        Require(at>=0 && at<=b.Length-2); return BinaryPrimitives.ReadUInt16BigEndian(b[at..]);
    }
    private static int B32(ReadOnlySpan<byte> b,int at)
    {
        Require(at>=0 && at<=b.Length-4); return checked((int)BinaryPrimitives.ReadUInt32BigEndian(b[at..]));
    }
    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> b,int at,int length)
    {
        Require(at>=0 && length>=0 && at<=b.Length-length); return b.Slice(at,length);
    }

    internal static Output Decode(string file, string name, string reader, CancellationToken token,string? origin=null,string? root=null)
    {
        using var input = File.OpenRead(file);
        Require(input.Length is >0 and <=GameAudioPorts.Limit);
        var data = new byte[(int)input.Length];
        input.ReadExactly(data);
        Require(Candidate(data,Path.GetExtension(name).ToLowerInvariant(),data.Length)==reader);
        token.ThrowIfCancellationRequested();
        if(reader=="HCA")return DecodeHca(data,file,token);
        return reader=="RPGMVO" ? Rpgmvo(data,origin??file,root,token) :
            Decode(data,reader,Path.GetExtension(name).ToLowerInvariant(),token);
    }

    private static Output Decode(byte[] data, string reader, string extension, CancellationToken token)
    {
        switch (reader)
        {
            case MebiusTag: return MebiusAudio(data,extension,token);
            case "EPG/AUDIO": return ReadEpegAudio(data,token);
            case "MIO": return EntisAudio(data,token);
            case "FCD": return AnchorAudio(data,token);
            case VnMakerFiles.Mp3Tag: VnMakerFiles.Restore(data,token);return Mpeg(data,token);
            case VnMakerFiles.OggTag: VnMakerFiles.Restore(data,token);return Ogg(data,token);
            case "PCM/AGS":
                int mode=data[3];
                return Pcm(data.AsSpan(4),(mode&1)+1, mode>=10?44100:22050,mode<=5?8:16);
            case "WAV/TMR-HIRO": return Pcm(data.AsSpan(9),2,44100,16);
            case "DWV":
                int channels=U16(data,10), rate=I32(data,12);
                Require(U16(data,8)==1 && channels>0 && rate>0);
                int width = (int)((long)I32(data,16)*8/rate/channels);
                Require(U16(data,20)==width/8*channels);
                return Pcm(Slice(data,28,I32(data,24)),channels,rate,width);
            case "PX/cTRK":
                int start=At(data,0,"fPX "u8)?8:0;
                var track=data.AsSpan(start);
                int header=I32(track,12), end=I32(track,4), type=U16(track,30);
                Require(header>=32 && header<end && end<=track.Length);
                var body=track[header..end];
                if (type==3) return Ogg(body.ToArray(),token);
                Require(type==0);
                return Pcm(body,U16(track,26),I32(track,20),U16(track,28));
            case "OGG/NNNN": return Ogg(LegacyCompression.Mokopro(data,token),token);
            case "VOI":
                int offset=32+data[30];Require(offset<data.Length);
                return Ogg(data[offset..],token);
            case "VMD": return Mpeg(Xor(data,0xe5),token);
            case "MRG": return Mpeg(Xor(data,0xff),token);
            case "EDIM":
                int startMpeg=checked(4+B32(data,0));Require(startMpeg<data.Length);
                return Mpeg(data[startMpeg..],token);
            case "OPUS":
                Require(BurikoArchive.OpusPages(data,token));return new(data,".opus",true);
            case "WMA":
                ValidateAudioAsf(data,token);return new(data,".wma",true);
            case "WAZ": return StandardWave(LegacyCompression.Lzss(data,token),token);
            case "PMW": return StandardWave(LegacyCompression.Inflate(Xor(data,0x21),token),token);
            case "CWV": return StandardWave(UnmaskCwv(data,token),token);
            case "WAV/AGS32I": return StandardWave(UnmaskAgs(data),token);
            case "WAV/0":
                int tail=(data[0]&0x42)==0x42?2:0;
                var clear = data.AsSpan(1,data.Length-1-tail).ToArray();
                Pisckiss(clear,data[0]);
                return At(clear,0,"OggS"u8)?Ogg(clear,token):StandardWave(clear,token);
            case "PWV": return StandardWave(Pwv(data,token),token);
            case "WAV/IKE": return StandardWave(Ike(data,token),token);
            case "MSF":
                Require(data.Length>=48);
                Span<byte> fmt = stackalloc byte[24];
                data.AsSpan(24,24).CopyTo(fmt);
                int key = unchecked((ushort)(101*U16(data,4)+778));
                for (int i=0;i<fmt.Length;i+=2) BinaryPrimitives.WriteUInt16LittleEndian(fmt[i..],(ushort)(U16(fmt,i)^key));
                return FormattedPcm(Slice(data,48,I32(fmt,0)),fmt[4..]);
            case "EZS": return Ezs(data);
            case "WAV/CSWARE": return Csware(data,token);
            case "VOC": return Creative(data,token);
            case "Macromedia.SND": return Director(data,token);
            case "WWA": return WildBug(data,token);
            case "WST": return MsAdpcmWst(data,token);
            case "WAF": return MsAdpcmWaf(data,token);
            case "WA1": return DecodeWa1(data,token);
            case "WA2": return DecodeWa2(data,token);
            case "WAV/PW": return BellDa(data,token);
            case "PCM/KAAS": return DecodeKaas(data,token);
            case "WV1": return DecodeWv1(data,token);
            case "WV5": return DecodeWv5(data,token);
            case "ADP": case "ADP/HYPATIA": return DecodeAdp(data,reader=="ADP/HYPATIA",token);
            case "ADP/CROSSNET": return DecodeCrossNet(data,token);
            case "WAPE": return DecodeWape(data,token);
            case "WAY": return DecodeWady(data,token);
            case "ADX": return DecodeAdx(data,token);
            case "RHA": return DecodeRha(data,token);
            default: return DecodeAdditional(data,reader,extension,token);
        }
    }

    private static Output Pcm(ReadOnlySpan<byte> data,int channels,int rate,int bits)
    {
        Require(data.Length is >0 and <=LegacyCompression.MaxOutput && channels is >=1 and <=8 &&
            rate is >=1000 and <=384000 && bits is 8 or 16 or 24 or 32 && data.Length%(channels*(bits/8))==0);
        return new(GameAudioPorts.MakeWave(data,channels,rate,bits),".wav");
    }
    private static Output FormattedPcm(ReadOnlySpan<byte> data,ReadOnlySpan<byte> format)
    {
        int channels=U16(format,2), rate=I32(format,4), bits=U16(format,14);
        Require(U16(format,0)==1 && U16(format,12)==channels*bits/8 &&
            U32(format,8)==(long)rate*channels*bits/8);
        return Pcm(data,channels,rate,bits);
    }
    private static Output Ogg(byte[] data,CancellationToken token)
    {
        Require(BurikoArchive.VorbisPages(data,token)); return new(data,".ogg");
    }
    private static Output Mpeg(byte[] data,CancellationToken token)
    {
        Require(MpegAudioFrames.Valid(data,token)); return new(data,".mp3");
    }
    private static Output StandardWave(byte[] data,CancellationToken token)
    {
        using var stream = new MemoryStream(data,false);
        Require(At(data,0,"RIFF"u8) && At(data,8,"WAVE"u8));
        var layout = GameAudioPorts.Inspect(stream,"WAV");
        return layout.Extension==".wav"?new(data,".wav"):new(GameAudioPorts.Decode(stream,layout,token),layout.Extension);
    }
    private static byte[] Xor(byte[] data,byte key)
    {
        for (int i=0;i<data.Length;i++) data[i]^=key;
        return data;
    }
    private static byte[] UnmaskCwv(byte[] data,CancellationToken token)
    {
        uint key=0x4b5ab4a5;
        for (int i=0;i<data.Length;i++)
        {
            if ((i&0xffff)==0) token.ThrowIfCancellationRequested();
            byte plain=(byte)(key^data[i]);data[i]=plain;
            key=((key<<9)|((key>>23)&0x1f0))^plain;
        }
        return data;
    }
    private static bool CheckAgsHeader(ReadOnlySpan<byte> h)
    {
        if (h.Length<12) return false;
        return (U32(h,8)^BitOperations.RotateLeft(U32(h,0)^0x46464952u,2))==0x45564157;
    }
    private static byte[] UnmaskAgs(byte[] data)
    {
        uint key = U32(data,0)^0x46464952u;
        Require(key!=0 && data.Length%4==0);
        LegacyCompression.ApplyAgs32Mask(data,key,default);
        return data;
    }
    private static bool CheckPisckissHeader(ReadOnlySpan<byte> h)
    {
        Span<byte> bytes=stackalloc byte[4];
        h.Slice(1,4).CopyTo(bytes);
        Pisckiss(bytes,h[0]);
        return bytes.SequenceEqual("RIFF"u8) || bytes.SequenceEqual("OggS"u8);
    }
    private static void Pisckiss(Span<byte> bytes,byte flags)
    {
        uint key=(uint)(flags&0xbd)^0x6a8cd4e7;
        for (int i=0;i<bytes.Length;i++)
        {
            bytes[i]^=(byte)key;
            key=(key<<1)|(((key&0x10000)^(key>>15))>>16);
        }
    }
    private static byte[] Pwv(byte[] src,CancellationToken token)
    {
        using var dst=new MemoryStream();
        for (int pos=0;pos<src.Length;)
        {
            token.ThrowIfCancellationRequested();
            int op=src[pos++];
            int length=op switch {0=>16,1 or 8=>8,15=>Slice(src,pos++,1)[0],_=>0};
            if (length==0 && pos==src.Length && op!=15) break;
            Require(length>0 && pos<=src.Length-length && dst.Length+Math.Max(length,16)<=LegacyCompression.MaxOutput);
            if (op is 1 or 8)
            {
                byte upper=op==1?(byte)0:(byte)255;
                for(int i=0;i<length;i++){dst.WriteByte(src[pos+i]);dst.WriteByte(upper);}
            }
            else dst.Write(src,pos,length);
            pos+=length;
        }
        return dst.ToArray();
    }
    private static Output Ezs(byte[] b)
    {
        Require(b.Length>=27 && I32(b,0)==b.Length-27);
        int extra=U16(b,21), bits=U16(b,19)^(extra&255);
        uint average=U32(b,13)^(uint)(extra&0xff00);
        int align=U16(b,17)^(int)(average&0xffff), channels=U16(b,7)^align;
        int rate=I32(b,9)^channels;
        Require((U16(b,5)^bits)==1 && bits is 8 or 16 && channels is 1 or 2 &&
            align==channels*bits/8 && average==(long)rate*align);
        return Pcm(b.AsSpan(27),channels,rate,bits);
    }
    private static Output Csware(byte[] b,CancellationToken token)
    {
        Require(b.Length>=47 && At(b,38,"data"u8) && I32(b,16)==18 &&
            I32(b,42)==b.Length-46 && U16(b,32)==U16(b,22));
        return ExpandSamples(b.AsSpan(46),U16(b,22),I32(b,24),static value=>{
            int signed=unchecked((sbyte)value);
            if(signed==-128)return short.MinValue;
            int magnitude=(int)(Math.Pow(10,(Math.Abs(signed)+44.8637)/38.0597)-14.5342);
            return (short)(magnitude*Math.Sign(signed));
        },token);
    }
    private static Output ExpandSamples(ReadOnlySpan<byte> bytes,int channels,int rate,Func<byte,short> decode,CancellationToken token)
    {
        Require(bytes.Length<=LegacyCompression.MaxOutput/2);
        byte[] samples=new byte[bytes.Length*2];
        for (int i=0;i<bytes.Length;i++)
        {
            if ((i&0xffff)==0) token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(i*2),decode(bytes[i]));
        }
        return Pcm(samples,channels,rate,16);
    }
}
