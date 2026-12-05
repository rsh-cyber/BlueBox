using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Lazy<ArchiveBlowfish> AimsTransform=new(() => new ArchiveBlowfish(Convert.FromHexString(
        "7D73F6E4F5815F7C7830C236EA3E8A76F7E048B585D777494C3DF50CBBFB2E44"+
        "FE25B7EBC7D933ABA82C64E8F0BDEB8D9D1DA2FC5909AAA4")));

    private static void ReadProfiledDatabase(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "BOX": ReadAoiBox(reader);break;
            case "PCARC": ReadPcArc(reader);break;
            case "DAT/GDP": ReadGuyzwareGdp(reader);break;
            case "NKPACK/NekoNovel": ReadNekoNovelPack(reader);break;
            case "PidaV1": ReadPidaV1(reader);break;
            case "EPK/Ellefin": ReadEllefinEpk(reader);break;
            case "PAK/vav": ReadFrontWingVav(reader);break;
            case "CMB": ReadPineSoftCmb(reader);break;
            case "YSK": ReadGPlayYsk(reader);break;
            case "KCAP": ReadSeleneKcap(reader);break;
            case "SDAT": ReadAquaSdat(reader);break;
            case "PACK/EXFS": ReadNekoWorksExfs(reader);break;
            case "PL00/KAGUYA": ReadKaguyaPl00(reader);break;
            case "ARC/AF01": ReadKaguyaAf01(reader);break;
            case "GAR/SAS5": ReadSasGar(reader);break;
            case "SEP5": ReadSasSep5(reader);break;
            case "MIP": ReadMinoriMip(reader);break;
            case "PL10/KAGUYA": ReadFirstFramePl10(reader);break;
            case "CHR/Palette": ReadPaletteChr(reader);break;
            case "CG/PARSLEY/1": ReadParsleyCgOne(reader);break;
            case "G2": ReadGlib2(reader);break;
            case "DAT/HED": ReadOriginHed(reader);break;
            case "EME": ReadEmonArchive(reader);break;
            case "NPA-SG": ReadNpaSteinsGate(reader);break;
            case "NPA": ReadNitroNpa(reader);break;
            case "NPK": ReadNitroNpk(reader);break;
            case "DAT/RepiPack": ReadRepiPack(reader);break;
            case "NOA": ReadNoa(reader);break;
            case "ERI/MULTI": ReadEriFrames(reader);break;
            case "DAT/NEKOPACK": ReadNekoNamedDat(reader);break;
            case "NEKOPACK/1": ReadNekoHashArchive(reader,false);break;
            case "NEKOPACK/2": ReadNekoHashArchive(reader,true);break;
            case "PAZ": ReadMusicaPaz(reader);break;
            case "CPZ": ReadPurpleCpz(reader);break;
            case "PACK/QLIE": ReadQliePack(reader);break;
            case "ARC/AI5WIN": ReadAi5Win(reader);break;
            case "MED": ReadMed(reader);break;
            case "TCD": ReadTopCat(reader);break;
            case "ARC/Tactics":case "ARC/Tactics/2": ReadTactics(reader,tag=="ARC/Tactics/2");break;
            case "IAR": ReadSasIar(reader);break;
            case "SEC5": ReadSasSec5(reader);break;
            case "DAT/MK2": ReadMaikaMk2(reader);break;
            case "PCK/AVG": ReadStrikesIndex(reader);break;
            case "DPK": ReadDacIndex(reader);break;
            case "MBL": ReadMarbleIndex(reader);break;
            case "MMA": ReadMnpMma(reader);break;
            case "A5R": ReadPinkyPackage(reader);break;
            case "PAK/G2": ReadGceArchive(reader);break;
            case "VAFS": ReadVafs(reader);break;
            case "BIN/PAC": ReadDigitalBin(reader);break;
            case "MRG/FC01": ReadFncMrg(reader,false);break;
            case "MRG/2": ReadFncMrg(reader,true);break;
            case "MCA": ReadFncMca(reader);break;
            case "BDF": ReadZyxBdf(reader);break;
            case "GAN": ReadIkuraGan(reader);break;
            case "PBZ": ReadPvnsPbz(reader);break;
            case "LST": ReadNextonList(reader);break;
            case "FLT": ReadFrontWingFlt(reader);break;
            case "DAT/Ail": ReadAilDat(reader);break;
            case "SAF": ReadRitsSaf(reader);break;
            case "CAF": ReadTailCaf(reader);break;
            case "ARC3": ReadCaramel3(reader);break;
            case "ARC4": ReadCaramel4(reader);break;
            case "ARC/KOGADO": ReadKogadoArc(reader);break;
            case "PCK/TAMAMO": ReadTamamoPack(reader);break;
            case "MGPK": ReadMgpk(reader);break;
            case "TAC": ReadTanukiTac(reader);break;
            case "PAK/VC": ReadCircusVc(reader);break;
            case "AR2": ReadLeafAr21(reader);break;
            case "PAK/KCAP": ReadLeafKcap(reader);break;
            case "GPC7": ReadNekoGpc7(reader);break;
            case "BIN/OZ": ReadPatisserieOz(reader);break;
            case "PAC/DAI": ReadDaiPac(reader);break;
            case "MGS": ReadMasysMgs(reader);break;
            case "YK/KOEI": ReadKoeiYk(reader);break;
            case "DAT/WEAPON": ReadWeaponDat(reader);break;
            case "BIN/UME": ReadUmeSectorBin(reader);break;
            case "LAX": ReadLambdaLax(reader);break;
            case "ARC/FOMA": ReadFoma(reader);break;
            case "BIN/ACPXPK": ReadFavoriteAcp(reader);break;
            case "DAT/PCG": ReadGrooverPcg(reader);break;
            case "PCD/IMAGE": ReadWitchPcd(reader);break;
            case "DAT/FLK": ReadSplushFlk(reader);break;
            case "BIN/HED": ReadElfHed(reader);break;
            case "BIN/RAIN": ReadRainBin(reader);break;
            case "DAT/JAM": ReadJam(reader);break;
            case "UNITY/FS": ReadUnityFsDirectory(reader);break;
            case "BIN/IDX": ReadUnityBin(reader);break;
            case "ASSETS/UNITY": ReadUnityAssets(reader);break;
            case "BYTES/UNITY": ReadUnityBytes(reader);break;
            case "DSM/UNITY": ReadUnityDsm(reader);break;
            case "PAC/NEXAS": ReadNexasPac(reader);break;
            case "DPM": ReadDpm(reader);break;
            case "SPACK": ReadSpack(reader);break;
            case "DAT/OMI": ReadOmi(reader);break;
            case "PCS": ReadPcs(reader);break;
            case "PAK/AGSI": ReadAgsiDirectory(reader,false);break;
            case "BDT": ReadAgsiDirectory(reader,true);break;
            case "PKK": ReadPkkDirectory(reader);break;
            case "DAT/CATF": ReadCatfDirectory(reader);break;
            case "ADS": ReadAdsDirectory(reader);break;
            case "NPF": ReadNpfDirectory(reader);break;
            case "GPK/STACK": ReadStackDirectory(reader);break;
            case "DAT/PMASTER": ReadPMaster(reader);break;
            case "PACK/AIMS": ReadAims(reader);break;
            case "DAT/GM": ReadEveGm(reader);break;
            case "MBM":case "PACK/BONK": ReadListedArchive(reader,tag);break;
            case "ARC/Cyberworks":case "ARC/Csystem":case "ARC/Csystem/2": ReadBellArchive(reader,tag);break;
            case "ACV":case "ARC/noncolor":case "DAT/MINATO": ReadNonColor(reader,tag);break;
            case "SMV": ReadSmv(reader);break;
            case "APP/Csystem": ReadBellAppendix(reader);break;
            default:throw new InvalidDataException("未支持的封包目录");
        }
    }

    private static void ReadPMaster(DirectoryReader reader)
    {
        const int headerLength=1024,recordWidth=16;
        var header=reader.Read(0,headerLength);
        long sum=0;
        for(int at=0;at<headerLength;at+=4)
        {
            sum+=U32(header.AsSpan(at));
            Check(sum<=200000);
        }
        int count=Count(sum),directorySize=count*recordWidth;
        var directory=reader.Read(headerLength,directorySize);
        PMasterPayload(directory,U32(header.AsSpan(0xd4)),reader.Cancellation);
        long namesAt=headerLength+directorySize,bodyAt=U32(directory.AsSpan(4));
        Check(bodyAt>namesAt && bodyAt<=reader.Length);
        var names=reader.Read(namesAt,checked((int)(bodyAt-namesAt)));
        PMasterPayload(names,U32(header.AsSpan(0x5c)),reader.Cancellation);
        for(int i=0;i<count;i++)
        {
            var row=directory.AsSpan(recordWidth*i,recordWidth);
            int name=checked((int)U32(row));
            long at=U32(row[4..]),length=U32(row[8..]);
            Check(name<names.Length && at>=bodyAt);
            reader.Add(CString(names.AsSpan(name,Math.Min(names.Length-name,1024)),true),
                at,length,Storage.PMasterKey,mask:row[12..].ToArray());
        }
    }

    private static byte[] PMasterPayload(byte[] data,uint seed,CancellationToken token)
    {
        Span<byte> key=stackalloc byte[256];
        uint value=unchecked(seed*2281+59455),chain=value^(value<<17);
        for(int i=0;i<key.Length;i++)
        {
            value=unchecked(((value>>5)^chain)*471-seed+chain);
            chain=value+87;
            value^=chain&91;
            key[i]=(byte)value;
            value>>=1;
        }
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            int lane=key[i&255];
            data[i]=(byte)(((data[i]^lane)+77+key[i%43]-lane)^35);
        }
        return data;
    }

    private static void ReadAims(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        const int width=80;
        long dataAt=8L+width*count;
        Check(dataAt<reader.Length);
        var rows=reader.Read(8,count*width);
        for(int i=0;i<count;i++)
        {
            var row=rows.AsSpan(width*i,width);
            string name=CString(row[..64],true);
            long offset=U32(row[72..]),length=U32(row[76..]);
            Check(offset>=dataAt && offset<=reader.Length && length<=reader.Length-offset);
            if(length>=8 && At(reader.Read(offset,4),"LZSS"u8))
            {
                int expanded=checked((int)reader.Dword(offset+4));
                Check(expanded>0 && expanded<=length-8 && ((length-8)&7)==0);
                reader.Add(name,offset,length,Storage.AimsCipher,expanded);
            }
            else reader.Add(name,offset,length);
        }
    }

    private static byte[] AimsPayload(byte[] data,int expanded,CancellationToken token)
    {
        Check(data.Length>=8 && At(data,"LZSS"u8) && expanded>0 && expanded<=data.Length-8);
        AimsTransform.Value.DecodeLittleEndianWords(data.AsSpan(8),token);
        return data.AsSpan(8,expanded).ToArray();
    }

    private static void ReadEveGm(DirectoryReader reader)
    {
        var signature=reader.Read(0,(int)Math.Min(128,reader.Length));
        int nul=signature.AsSpan().IndexOf((byte)0);
        Check(nul>=5 && At(signature,"GM1.0"u8));
        int head=(nul+5)&~3;
        var fields=reader.Read(head,18);
        int origin=U16(fields);
        long at=0xc00L+U32(fields.AsSpan(6));
        long indexLength=U32(fields.AsSpan(2));
        int count=Count(U32(fields.AsSpan(10)));
        long end=indexLength>0?checked(at+indexLength):reader.Length;
        Check(at<end && end<=reader.Length && count*10L<=end-at);
        for(int i=0;i<count;i++)
        {
            var row=reader.Read(at,9);
            int length=row[8];
            Check(length>0 && length<=end-at-9);
            string name=CString(reader.Read(at+9,length));
            long start=origin+U32(row),stored=U32(row.AsSpan(4));
            Check(start<=reader.Length && stored<=reader.Length-start);
            var prefix=reader.Read(start,(int)Math.Min(10,stored));
            if(prefix.Length>=2 && prefix[0] is >=(byte)'B' and <=(byte)'E' && prefix[1]==(byte)'1')
            {
                Check(stored>=25);
                int unpacked=checked((int)U32(prefix.AsSpan(6)));
                Check(unpacked>0 && unpacked<=LegacyCompression.MaxOutput);
                reader.Add(name,start,stored,Storage.EveBpr,unpacked);
            }
            else reader.Add(name,start,stored);
            at+=9+length;
        }
    }

    private static byte[] EvePayload(byte[] data,int length,CancellationToken token)
    {
        Check(data.Length>=25);
        if(data[0]=='E')
        {
            (data[17],data[23])=(data[23],data[17]);
            (data[19],data[24])=(data[24],data[19]);
        }
        var clear=LegacyCompression.Lzss(data.AsSpan(10),token,length);
        if(!At(clear,"BPR01"u8))return clear;
        int p=5;
        using var body=new MemoryStream();
        byte[] repeated=new byte[65536];
        while(p<clear.Length && clear[p]!=255)
        {
            token.ThrowIfCancellationRequested();
            int control=clear[p++];
            Check(clear.Length-p>=4);
            int count=checked((int)U32(clear.AsSpan(p)));
            p+=4;
            Check(count<=LegacyCompression.MaxOutput-body.Length);
            if(control==1)
            {
                Check(p<clear.Length);
                Array.Fill(repeated,clear[p++]);
                for(int remaining=count;remaining>0;)
                {
                    token.ThrowIfCancellationRequested();
                    int chunk=Math.Min(repeated.Length,remaining);
                    body.Write(repeated,0,chunk);
                    remaining-=chunk;
                }
            }
            else
            {
                Check(count<=clear.Length-p);
                body.Write(clear,p,count);
                p+=count;
            }
        }
        return body.ToArray();
    }

    private static void ReadBellAppendix(DirectoryReader reader)
    {
        long index=4+2L*reader.Dword(0);
        Check(index>4 && index<=reader.Length-16);
        var size=reader.Read(index,16);
        int expanded=BellNumber(size.AsSpan(0,8)),stored=BellNumber(size.AsSpan(8,8));
        Check(expanded is >4 and <=16*1024*1024 && stored>0 && stored<=reader.Length-index-16);
        var rows=LegacyCompression.Lzss(reader.Read(index+16,stored,LegacyCompression.MaxOutput),reader.Cancellation,expanded);
        ReadBellRows(reader,rows,"APP/Csystem",index+16+stored,0);
    }

    private static int BellNumber(ReadOnlySpan<byte> encoded)
    {
        int value=0;
        foreach(byte octet in encoded)
        {
            int digit=octet==255?0:octet^127;
            Check(digit<=9);
            value=10*value+digit;
        }
        return value;
    }

    private static byte[] DecodeProfiledDatabase(byte[] body,Entry entry,CancellationToken token)=>entry.Method switch
    {
        Storage.PMasterKey=>PMasterPayload(body,U32(entry.Buffer!),token),
        Storage.AimsCipher=>AimsPayload(body,entry.Expanded,token),
        Storage.EveBpr=>EvePayload(body,entry.Expanded,token),
        _=>throw new InvalidDataException("载荷变体待验证。")
    };
}
