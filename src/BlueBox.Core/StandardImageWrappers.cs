using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) StandardWrapper(byte[] data,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "FG/FWGI":
                Need(data.Length>=0x1b0 && I(data,4)==1);
                int start=checked(4+I(data,0x128)),bytes=I(data,0x12c);
                Need(start>=0x1b0 && bytes>=54 && start<=data.Length-bytes);
                return (data.AsSpan(start,bytes).ToArray(),".bmp");
            case "PNG/RC4": return (PngRc4(data,token),".png");
            case "GAX": return (GaxPng(data,token),".png");
            case "TIFF":
                var tiff=DecodeTiff(data,token);
                return Encode(tiff.Width,tiff.Height,tiff.Bgra,token);
            case "HG2":
                var cat=Hg2Image.Decode(data,false,token);
                return Encode(cat.Width,cat.Height,cat.Bgra,token);
            case "PGD/00_C": case "PGD/11_C": case "PGD/TGA":
                var classic=PgdDecoder.Decode(data,token:token);
                return Encode(classic.Width,classic.Height,classic.Bgra,token);
            default: return RestoreEngineRaster(data,tag,token);
        }
    }

    private static PgdRaster DecodeTiff(byte[] data,CancellationToken token,bool singleRaster=false)
    {
        Need(data.Length>=14);
        bool big=data[0]=='M';
        ushort Word(int pos)=>big?BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos)):BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos));
        uint Dword(int pos)=>big?BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos)):BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
        int table=checked((int)Dword(4));
        Need(table>=8 && table<=data.Length-6);
        int rows=Word(table);
        Need(rows>0 && table+6+12L*rows<=data.Length);
        if(singleRaster && Dword(table+2+12*rows)!=0)throw MultipleRasters();
        int width=0,height=0;
        for(int i=0;i<rows;i++)
        {
            int p=table+2+12*i, field=Word(p);
            if(field is not (256 or 257))continue;
            int type=Word(p+2);Need(type is 3 or 4 && Dword(p+4)==1);
            int value=type==3?Word(p+8):checked((int)Dword(p+8));
            if(field==256){Need(width==0);width=value;}
            else {Need(height==0);height=value;}
        }
        _=PixelCount(width,height);
        token.ThrowIfCancellationRequested();
        return new(){Width=width,Height=height,Bgra=HgJpeg.Decode(data,width,height)};
    }

    private static byte[] PngRc4(byte[] bytes,CancellationToken token)
    {
        byte[] key=SHA1.HashData("Hlk9D28p"u8);
        Span<byte> states=stackalloc byte[256];
        for(int i=0;i<states.Length;i++)states[i]=(byte)i;
        int j=0;
        for(int i=0;i<states.Length;i++)
        {
            j=(j+states[i]+key[i&15])&255;
            (states[i],states[j])=(states[j],states[i]);
        }
        j=0;int at=0;
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            at=(at+1)&255;j=(j+states[at])&255;
            (states[at],states[j])=(states[j],states[at]);
            bytes[i]^=states[(states[at]+states[j])&255];
        }
        return bytes;
    }

    private static byte[] GaxPng(byte[] input,CancellationToken token)
    {
        Need(input.Length>=48);
        var bytes=input.AsSpan(20);
        DecryptCrowdData(input.AsSpan(4,16),bytes,token);
        return bytes.ToArray();
    }

    internal static void DecryptCrowdData(Span<byte> key,Span<byte> bytes,CancellationToken token)
    {
        for(int start=0;start<bytes.Length;start+=16)
        {
            if((start&0xffff)==0)token.ThrowIfCancellationRequested();
            int end=Math.Min(16,bytes.Length-start);
            for(int i=0;i<end;i++)bytes[start+i]^=key[i];
            if(end==16)NextGaxKey(key,bytes[start+14]);
        }
    }

    private static void NextGaxKey(Span<byte> key,int code)
    {
        switch(code&7)
        {
            case 0:
                key[0]=(byte)(key[0]+code);key[3]=(byte)(key[3]+code+2);
                key[4]=(byte)(key[2]+code+11);key[8]=(byte)(key[6]+7);
                break;
            case 1:
                key[2]=(byte)(key[9]+key[10]);key[6]=(byte)(key[7]+key[15]);
                key[8]=(byte)(key[8]+key[1]);key[15]=(byte)(key[3]+key[5]);
                break;
            case 2:
                key[1]=(byte)(key[1]+key[2]);key[5]=(byte)(key[5]+key[6]);
                key[7]=(byte)(key[7]+key[8]);key[10]=(byte)(key[10]+key[11]);
                break;
            case 3:
                key[9]=(byte)(key[1]+key[2]);key[11]=(byte)(key[5]+key[6]);
                key[12]=(byte)(key[7]+key[8]);key[13]=(byte)(key[10]+key[11]);
                break;
            case 4:
                key[0]=(byte)(key[1]+111);key[3]=(byte)(key[4]+71);
                key[4]=(byte)(key[5]+17);key[14]=(byte)(key[15]+64);
                break;
            case 5:
                key[2]=(byte)(key[2]+key[10]);key[4]=(byte)(key[5]+key[12]);
                key[6]=(byte)(key[8]+key[14]);key[8]=(byte)(key[0]+key[11]);
                break;
            case 6:
                key[9]=(byte)(key[1]+key[11]);key[11]=(byte)(key[3]+key[13]);
                key[13]=(byte)(key[5]+key[15]);key[15]=(byte)(key[7]+key[9]);
                goto case 7;
            case 7:
                key[1]=(byte)(key[5]+key[9]);key[2]=(byte)(key[6]+key[10]);
                key[3]=(byte)(key[7]+key[11]);key[4]=(byte)(key[8]+key[12]);
                break;
        }
    }
}
