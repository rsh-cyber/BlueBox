using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static bool IsDirectorStamp(ReadOnlySpan<byte> h)=>At(h,"XFIR"u8) || At(h,"RIFX"u8);
    private static bool IsSwfStamp(ReadOnlySpan<byte> h)=>At(h,"FWS"u8) || At(h,"CWS"u8);

    private static long DirectorArchiveBase(DirectoryReader reader)
    {
        if(IsDirectorStamp(reader.Read(0,4)))return 0;
        Check(At(reader.Read(0,2),"MZ"u8));
        var pe=ArchivePeHeaders(reader);
        long start=pe.PEHeader!.SizeOfHeaders;
        foreach(var section in pe.SectionHeaders)
        {
            Check(section.PointerToRawData>=0 && section.SizeOfRawData>=0);
            if(section.SizeOfRawData>0)start=Math.Max(start,(long)section.PointerToRawData+section.SizeOfRawData);
        }
        var target=reader.Read(start,8);
        if(At(target,"10JP"u8) || At(target,"59JP"u8))start=U32(target.AsSpan(4));
        Check(At(reader.Read(start,4),"XFIR"u8));
        return start;
    }

    private static void ReadDirectorArchive(DirectoryReader reader)
    {
        long start=DirectorArchiveBase(reader);
        var header=reader.Read(start,28).AsSpan();
        bool little=At(header,"XFIR"u8);
        Check(little || At(header,"RIFX"u8));
        Check(DirectorFourCc(header[8..],little) is "MV93" or "MC95" && DirectorFourCc(header[12..],little)=="imap");
        long end=start+8+DirectorDword(header[4..],little),map=DirectorDword(header[24..],little);
        Check(end<=reader.Length && map>=start+28 && map<=end-32);
        var mapHead=reader.Read(map,32).AsSpan();
        Check(DirectorFourCc(mapHead,little)=="mmap");
        int metadata=DirectorWord(mapHead[8..],little),rowSize=DirectorWord(mapHead[10..],little);
        int count=Count(DirectorDword(mapHead[16..],little));
        uint mapBytes=DirectorDword(mapHead[4..],little);
        Check(metadata>=24 && rowSize>=20 && count<=DirectorDword(mapHead[12..],little) && mapBytes<=end-map-8 &&
            mapBytes>=metadata+(long)count*rowSize && (long)count*rowSize<=32*1024*1024);
        var table=reader.Read(map+8+metadata,count*rowSize).AsSpan();
        bool keyTable=false,config=false,cast=false;
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=table.Slice(i*rowSize,rowSize);
            string code=DirectorFourCc(row,little);
            uint length=DirectorDword(row[4..],little),at=DirectorDword(row[8..],little);
            if(at==uint.MaxValue || length==0)continue;
            Check(at>=start+12 && at<=end-8-length);
            switch(code)
            {
                case "KEY*":
                    Check(length>=12);
                    var directory=reader.Read(at+8L,12).AsSpan();
                    uint slots=DirectorDword(directory[4..],little),used=DirectorDword(directory[8..],little);
                    Check(used<=slots && slots<=(length-12)/12);
                    keyTable=true;
                    continue;
                case "VWCF":case "DRCF":
                    Check(length>=0x48);
                    config=true;
                    continue;
                case "CAS*":case "MCsL":
                    cast=true;
                    continue;
            }
            if(code is not ("RTE0" or "RTE1" or "FXmp" or "VWFI" or "VWSC" or "Lscr" or "STXT" or "XMED" or "File"))continue;
            var section=reader.Read(at,8).AsSpan();
            Check(DirectorFourCc(section,little)==code && DirectorDword(section[4..],little)==length);
            string name=i.ToString("D6",CultureInfo.InvariantCulture)+"."+code;
            long payload=at+8L;
            if(code=="STXT")
            {
                Check(length>=8);
                var text=reader.Read(payload,8).AsSpan();
                uint skip=U32Be(text),bytes=U32Be(text[4..]);
                Check(skip>=8 && skip<=length && bytes<=length-skip);
                reader.Add(name,payload+skip,bytes,role:"script");
            }
            else if(code=="File")reader.Add(name,at,length+8L);
            else reader.Add(name,payload,length);
        }
        Check(keyTable && config && cast);
    }

    private static int DirectorWord(ReadOnlySpan<byte> data,bool little)=>little?U16(data):BinaryPrimitives.ReadUInt16BigEndian(data);

    private static uint DirectorDword(ReadOnlySpan<byte> data,bool little)=>little?U32(data):U32Be(data);

    private static string DirectorFourCc(ReadOnlySpan<byte> data,bool little)
    {
        Span<byte> code=stackalloc byte[4];
        data[..4].CopyTo(code);
        if(little)code.Reverse();
        return Encoding.ASCII.GetString(code);
    }

    private sealed class SwfAudioTrack(int id)
    {
        internal int Id { get; }=id;
        internal int Size { get; set; }
        internal List<ReadOnlyMemory<byte>> Blocks { get; }=[];
    }

    private static void ReadSwfArchive(DirectoryReader reader)
    {
        var header=reader.Read(0,8).AsSpan();
        Check(IsSwfStamp(header));
        uint declared=U32(header[4..]);
        Check(declared>8 && declared<=LegacyCompression.MaxOutput && reader.Length<=LegacyCompression.MaxOutput);
        int unpacked=(int)declared-8;
        byte[] wire=reader.Read(8,(int)(reader.Length-8),LegacyCompression.MaxOutput);
        byte[] body=header[0]=='C'?LegacyCompression.Inflate(wire,reader.Cancellation,unpacked):wire;
        Check(body.Length==unpacked && body.Length>=5);
        int rectBits=body[0]>>3;
        int at=(5+rectBits*4+7)/8+4;
        Check(at<=body.Length);
        var audio=new List<SwfAudioTrack>();
        SwfAudioTrack? current=null;
        int tags=0;
        while(at<body.Length)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(++tags<=1000000 && at<=body.Length-2);
            int value=U16(body.AsSpan(at)),tag=value>>6,bytes=value&63;
            at+=2;
            if(bytes==63)
            {
                Check(at<=body.Length-4);
                bytes=checked((int)U32(body.AsSpan(at)));
                at+=4;
            }
            Check(bytes<=body.Length-at);
            if(tag==39)
            {
                Check(bytes>=4);
                at+=4;
                continue;
            }
            var data=body.AsMemory(at,bytes);
            at+=bytes;
            if(tag is 18 or 45)
            {
                Check(data.Length>=2);
                current=null;
                if((data.Span[1]&0x30)==0x20)
                {
                    Check(data.Length>2);
                    current=new(U16(data.Span));
                    audio.Add(current);
                }
            }
            else if(tag==19 && current!=null)
            {
                Check(bytes>=4 && bytes-4<=LegacyCompression.MaxOutput-current.Size);
                current.Size+=bytes-4;
                current.Blocks.Add(data[4..]);
            }
            else if(data.Length>2)
            {
                string name=AssetOrdinal(reader.Stem,U16(data.Span),5);
                if(tag==6)AddSwfMember(reader,name,data[2..],tag,"image");
                else if(tag is 20 or 21 or 35 or 36)AddSwfMember(reader,name,data,tag,"image");
                else if(tag is 8 or 12)AddSwfMember(reader,name,data,tag,"");
                else if(tag==14)
                {
                    int skip=(data.Span[2]>>4)==2?9:2;
                    Check(skip<=data.Length);
                    AddSwfMember(reader,name,data[skip..],tag,"audio");
                }
            }
        }
        foreach(var track in audio)
        {
            if(track.Size==0)continue;
            byte[] stream=new byte[track.Size];
            int cursor=0;
            foreach(var block in track.Blocks)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                block.Span.CopyTo(stream.AsSpan(cursor));
                cursor+=block.Length;
            }
            reader.Add(AssetOrdinal(reader.Stem,track.Id,5),0,Math.Min(stream.Length,reader.Length),Storage.Memory,
                bits:18,mask:stream,role:"audio");
        }
    }

    private static void AddSwfMember(DirectoryReader reader,string name,ReadOnlyMemory<byte> data,int tag,string role)=>
        reader.Add(name,0,Math.Min(data.Length,reader.Length),Storage.Memory,bits:tag,mask:data.ToArray(),role:role);

    private static string SwfMemberName(Entry entry,ReadOnlySpan<byte> raw)
    {
        if(entry.Role=="audio" && (At(raw,"ID3"u8) || raw.Length>=2 && raw[0]==255 && (raw[1]&0xe0)==0xe0))
            return entry.Name+".mp3";
        if(entry.Bits==6 && raw.Length>=3 && raw[0]==255 && raw[1]==216 && raw[2]==255)return entry.Name+".jpg";
        return entry.Name;
    }

    private static byte[]? SwfMemberPreview(Entry entry,byte[] raw,CancellationToken token)
    {
        if(entry.Bits is not (20 or 36) || raw.Length<7 || raw[2]!=5)return null;
        try{return LegacyPictures.ReadSwfArgb(raw,entry.Bits==36,token);}
        catch(Exception ex) when(ex is InvalidDataException or IOException or OverflowException){return null;}
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] ReadSwfArgb(byte[] input,bool alpha,CancellationToken token)
    {
        int width=U(input,3),height=U(input,5),count=PixelCount(width,height);
        Need(count<=MaxBytes/4);
        byte[] bgra=LegacyCompression.Inflate(input.AsSpan(7),token,count*4);
        for(int i=0;i<bgra.Length;i+=4)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            byte a=bgra[i],r=bgra[i+1],g=bgra[i+2],b=bgra[i+3];
            bgra[i]=b;
            bgra[i+1]=g;
            bgra[i+2]=r;
            bgra[i+3]=alpha?a:(byte)255;
        }
        return Raster(width,height,bgra,4,false,true,token).Body;
    }
}
