using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly byte[] UnityBinKey=Convert.FromBase64String("YzZlYWhicTlzanVhd2h2ZHI5a3ZocHNtNXF2MzkzZ2E=");
    private static readonly byte[] UnityBinIv=Convert.FromBase64String("QVJDLVBBQ0tQQVNTV09SRA==");
    private static readonly UTF8Encoding UnityBinText=new(false,true);

    private static void ReadUnityBin(DirectoryReader archive)
    {
        byte[] index=Sidecar(archive,archive.Stem+".idx");
        int position=0;
        using var aes=Aes.Create();
        aes.Key=UnityBinKey;
        while(position<index.Length)
        {
            archive.Cancellation.ThrowIfCancellationRequested();
            Check(position<=index.Length-4);
            int length=BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(position));
            position+=4;
            Check(length>0 && length%16==0 && length<=index.Length-position && length<=1024*1024);
            byte[] fields;
            try{fields=aes.DecryptCbc(index.AsSpan(position,length),UnityBinIv,PaddingMode.PKCS7);}
            catch(CryptographicException e){throw new InvalidDataException("Unity BIN/IDX 的目录块或参数未通过校验。",e);}
            position+=length;
            var (name,offset,size)=new UnityBinRecord(fields).ReadEntry();
            Check(size>=16 && size%16==0);
            archive.Add(name,offset,size,Storage.UnityBinEntry);
        }
    }

    private static byte[] RestoreUnityBin(byte[] bytes)
    {
        try
        {
            using var aes=Aes.Create();
            aes.Key=UnityBinKey;
            return aes.DecryptCbc(bytes,UnityBinIv,PaddingMode.PKCS7);
        }
        catch(CryptographicException e){throw new InvalidDataException("Unity BIN/IDX 的条目解码未通过填充校验。",e);}
    }

    private sealed class UnityBinRecord(byte[] bytes)
    {
        private int position;

        internal (string Name,int Offset,int Size) ReadEntry()
        {
            int header=Byte();
            Check(header is >=0x83 and <=0x8f);
            int count=header&15;
            string? name=null;
            int offset=-1,size=-1;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            for(int i=0;i<count;i++)
            {
                int marker=Byte();
                Check(marker is >=0xa1 and <=0xbf);
                string field=String(marker&31);
                Check(seen.Add(field));
                marker=Byte();
                if(field=="fileName")
                    name=ReadString(marker);
                else if(field=="index")
                    offset=ReadNumber(marker);
                else if(field=="size")
                    size=ReadNumber(marker);
                else if(marker==0xda || marker is >=0xa0 and <=0xbf)
                    ReadString(marker);
                else
                    ReadNumber(marker);
            }
            Check(name!=null && offset>=0 && size>0 && position==bytes.Length);
            return (name!.TrimStart('/','\\'),offset,size);
        }

        private byte Byte()=>Read(1)[0];
        private ReadOnlySpan<byte> Read(int length)
        {
            Check(length>=0 && length<=bytes.Length-position);
            int start=position;
            position+=length;
            return bytes.AsSpan(start,length);
        }
        private string String(int length)
        {
            Check(length<=1024);
            return UnityBinText.GetString(Read(length));
        }

        private string ReadString(int marker)
        {
            if(marker is >=0xa0 and <=0xbf)return String(marker&31);
            if(marker==0xda)return String(BinaryPrimitives.ReadUInt16BigEndian(Read(2)));
            throw new InvalidDataException("Unity BIN/IDX 的文本字段布局无效。");
        }

        private int ReadNumber(int marker)=>marker switch {
            <0x80=>marker,
            0xd0=>unchecked((sbyte)Byte()),
            0xd1=>BinaryPrimitives.ReadInt16BigEndian(Read(2)),
            0xd2=>BinaryPrimitives.ReadInt32BigEndian(Read(4)),
            _=>throw new InvalidDataException("Unity BIN/IDX 的整数字段布局无效。")
        };
    }
}
