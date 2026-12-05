using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static class ValkyriaArchive
{
    internal const string Owner = "ArcFormats|GameRes.Formats.Valkyria.OdnOpener";
    internal const string Relative16 = "ODN/relative/16";
    internal const string Absolute16 = "ODN/absolute/16";
    internal const string Absolute24 = "ODN/absolute/24";
    private const int MaxEntries = 200000;
    private sealed record Entry(string Name, long Offset);
    private sealed record Index(List<Entry> Entries, bool TransformScripts, bool Relative, int Stride)
    {
        internal string Layout => Relative ? Relative16 : Stride == 16 ? Absolute16 : Absolute24;

        internal long LengthAt(int slot, long end) =>
            (slot + 1 < Entries.Count ? Entries[slot + 1].Offset : end) - Entries[slot].Offset;
    }

    internal sealed record VerifiedDirectory(string Layout, (string Name, long Offset, long Length)[] Rows);

    private static void Check(bool value)
    {
        if (!value) throw new InvalidDataException("ODN 目录名、偏移、终止记录或条目边界无效");
    }
    private static bool Record(ReadOnlySpan<byte> row, out uint offset)
    {
        offset = 0;
        if (row.Length < 16) return false;
        for (int i = 0; i < 8; i++)
            if (!(char.IsAsciiLetterOrDigit((char)row[i]) || row[i] == (byte)'_')) return false;
        return uint.TryParse(Encoding.ASCII.GetString(row[8..16]), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out offset);
    }
    private static void Transform(Span<byte> bytes, long offset)
    {
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= unchecked((byte)~(offset+i));
    }
    private static bool Header(byte[] head, out bool encrypted, out uint first)
    {
        encrypted = false;
        if (Record(head, out first)) return true;
        if (head.Length < 16) return false;
        Span<byte> decoded = stackalloc byte[16];
        head.AsSpan(0,16).CopyTo(decoded);
        Transform(decoded,0);
        encrypted = Record(decoded, out first) && first == 0;
        return encrypted;
    }
    private static Index Directory(FileStream stream, CancellationToken token)
    {
        byte[] header = new byte[(int)Math.Min(48,stream.Length)];
        stream.ReadExactly(header);
        Check(Header(header,out bool encrypted,out uint first));
        bool relative = first == 0;
        int stride = 16;
        if (!relative)
        {
            bool Fits(int width) => first >= width && first % width == 0 && first / width <= MaxEntries
                && (first == width || (header.Length >= width+16 && Record(header.AsSpan(width),out _)));
            bool shortRows = Fits(16), longRows = Fits(24);
            if (longRows && shortRows) longRows = !header.AsSpan(0,4).SequenceEqual(header.AsSpan(16,4));
            Check(shortRows || longRows);
            stride = longRows ? 24 : 16;
            Check(first < stream.Length);
        }
        stream.Position = 0;
        var entries = new List<Entry>();
        var row = new byte[stride];
        bool transformScripts = true;
        while (relative || stream.Position < first)
        {
            token.ThrowIfCancellationRequested();
            long pos = stream.Position;
            stream.ReadExactly(row);
            if (encrypted) Transform(row,pos);
            if (relative && (row.AsSpan().SequenceEqual("ffffffffffffffff"u8) ||
                row.AsSpan().SequenceEqual("END_ffffffffffff"u8) || row.AsSpan().StartsWith("HIME_END"u8)))
            {
                if (row.AsSpan().StartsWith("HIME_END"u8)) stream.Position += 8;
                transformScripts = encrypted || !row.AsSpan().SequenceEqual("ffffffffffffffff"u8);
                break;
            }
            Check(Record(row,out uint offset));
            Check(entries.Count < MaxEntries);
            Check(entries.Count==0 || offset>=entries[^1].Offset);
            entries.Add(new(Encoding.ASCII.GetString(row,0,8),offset));
        }
        long baseOffset = relative ? stream.Position : 0;
        Check(entries.Count>0 && entries[0].Offset+baseOffset == stream.Position);
        for (int i=0;i<entries.Count;i++)
        {
            long start=baseOffset+entries[i].Offset;
            Check(start<=stream.Length);
            entries[i]=entries[i] with {Offset=start};
        }
        if(entries[^1].Offset==stream.Length) entries.RemoveAt(entries.Count-1);
        Check(entries.Count>0);
        return new(entries,transformScripts,relative,stride);
    }

    internal static VerifiedDirectory? ReadVerifiedDirectory(string path, string expectedHash, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        var index = Directory(stream, token);
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int n;
        while ((n = stream.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, n);
        }
        if (!StringComparer.OrdinalIgnoreCase.Equals(expectedHash, Convert.ToHexString(hash.GetHashAndReset()))) return null;
        return new(index.Layout, index.Entries.Select((row, slot) => (row.Name, row.Offset, index.LengthAt(slot, stream.Length))).ToArray());
    }
    internal static bool Inspect(ScanInventory scan, ScanFile file, byte[] head)
    {
        bool named=file.Extension is ".odn" or ".pni" or ".dat";
        if (!Header(head,out _,out _) || (!named && file.Length<48)) return false;
        try
        {
            using var stream=File.OpenRead(file.Path);
            var index=Directory(stream,scan.Token);
            string detail=$"ODN 目录及 {index.Entries.Count:N0} 项边界已核验";
            scan.Findings.Add(new(){File=file,EngineId="valkyria",Format="ODN",Role="archive",NativeReadable=true,Strong=true,Entries=index.Entries.Count,Description=detail});
            scan.Report.ReaderTrials.Add(new(Path.GetRelativePath(scan.Selected,file.Path),Owner,"directory-read","accepted",detail,"逐项解码并核对载荷"));
            return true;
        }
        catch(Exception ex) when(ex is InvalidDataException or EndOfStreamException)
        {
            if(named) scan.Report.ReaderTrials.Add(new(Path.GetRelativePath(scan.Selected,file.Path),Owner,"candidate","directory-invalid",ex.Message,"保留未识别来源并检查其他入口"));
            return false;
        }
    }
    private static byte[] ReadBytes(FileStream stream,long offset,long length)
    {
        if(length>128L*1024*1024) throw new InvalidDataException("单项内存解码超过 128 MiB");
        byte[] data=new byte[(int)length];
        stream.Position=offset;
        stream.ReadExactly(data);
        return data;
    }
    private static byte[] Pcm(byte[] samples)
    {
        using var memory=new MemoryStream(44+samples.Length);
        using var writer=new BinaryWriter(memory);
        writer.Write("RIFF"u8);writer.Write(36+samples.Length);writer.Write("WAVEfmt "u8);
        writer.Write(16);writer.Write((short)1);writer.Write((short)1);
        writer.Write(44100);writer.Write(88200);writer.Write((short)2);writer.Write((short)16);
        writer.Write("data"u8);writer.Write(samples.Length);writer.Write(samples);
        return memory.ToArray();
    }
    internal static IEnumerable<ResourceSlice> Read(string path,CancellationToken token,Action<string,string,string>? reject)
    {
        using var stream=File.OpenRead(path);
        var index=Directory(stream,token);
        var header=new byte[12];
        for(int i=0;i<index.Entries.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            var entry=index.Entries[i];
            long length=index.LengthAt(i,stream.Length);
            string name=entry.Name, prefix=name[..4], role="other", extension=".bin";
            byte[]? data=null;
            byte key=0;
            stream.Position=entry.Offset;
            int n=(int)Math.Min(length,header.Length);stream.ReadExactly(header,0,n);
            try
            {
                if(prefix is "scrp" or "menu" or "sysm")
                {
                    if(index.TransformScripts){data=ReadBytes(stream,entry.Offset,length);Transform(data,entry.Offset);}
                    role=prefix=="scrp"?"scenario":"config";extension=".txt";
                }
                else if(prefix=="hime" && length%2==0)
                {
                    data=Pcm(ReadBytes(stream,entry.Offset,length));role="pcm";extension=".wav";
                }
                else if(n>=4 && (header.AsSpan(0,4).SequenceEqual("OggS"u8) || header.AsSpan(0,4).SequenceEqual("Bjj^"u8)))
                {
                    extension=".ogg";role="audio";key=(byte)(header[0]=='B'?13:0);
                }
                else if(n==12 && header.AsSpan(0,4).SequenceEqual("RIFF"u8) && header.AsSpan(8,4).SequenceEqual("WAVE"u8))
                {extension=".wav";role="audio";}
                else if(prefix is "back" or "phii" or "psss" or "data" or "codn" or "cccc" or "fund" or "puni" or "wind")
                {extension=".odnr";role="image";}
            }
            catch(InvalidDataException e){reject?.Invoke(path,name,e.Message);extension=".stored";role="other";}
            yield return new(path,name+extension,entry.Offset,length,data,"ODN"){OriginalName=name,ArchiveIndex=i,ArchiveLayout=index.Layout,Role=role,XorKey=key};
        }
    }
    internal static (string Kind,string Category) Classify(ResourceSlice s) => s.Role switch{
        "image"=>("image","其他图像"),"audio" or "pcm"=>("audio","其他音频"),
        "scenario"=>("script","剧情脚本"),"config"=>("script","脚本与配置"),_=>("other","其他资源")};
}
