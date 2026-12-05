using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

// The index grammar admits only a dictionary of filenames to lists of numeric extent tuples.
// Constructors, callable references and pickle extensions have no representation here.
internal static class RpaArchive
{
    private const int MaxIndex=32*1024*1024, MaxParts=500000, MaxEntries=100000, MaxJoined=256*1024*1024;
    private static readonly Encoding Utf8=new UTF8Encoding(false,true);
    private sealed record Part(long Offset,long Length,byte[] Prefix);
    private sealed record Entry(string Name,List<Part> Parts,long Stored,long Output);
    private sealed record DirectoryData(List<Entry> Entries,List<string> Warnings);

    internal static bool HasSignature(ReadOnlySpan<byte> data) =>
        data.StartsWith("RPA-2.0 "u8) || data.StartsWith("RPA-3.0 "u8) || data.StartsWith("RPA-3.2 "u8);

    internal static (int Count,string Warning) Probe(string path,CancellationToken token)
    {
        try{
            using var stream=File.OpenRead(path);
            var index=ReadDirectory(stream,path,token);
            return (index.Entries.Count,string.Join("；",index.Warnings.Take(3)));
        }catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException or OverflowException or UnauthorizedAccessException){
            return (0,e.Message);
        }
    }

    internal static IEnumerable<ResourceSlice> Read(string path,List<string> warnings,CancellationToken token)
    {
        using var input=File.OpenRead(path);
        DirectoryData? directory=null;
        try{directory=ReadDirectory(input,path,token);}
        catch(Exception e) when(e is InvalidDataException or IOException or ArgumentException or OverflowException){
            warnings.Add(Path.GetFileName(path)+"："+e.Message);
        }
        if(directory==null)yield break;
        warnings.AddRange(directory.Warnings.Select(s=>Path.GetFileName(path)+"："+s));
        foreach(var entry in directory.Entries){
            token.ThrowIfCancellationRequested();
            var first=entry.Parts[0];
            if(entry.Parts.Count==1 && first.Prefix.Length==0){
                yield return new(path,entry.Name,first.Offset,entry.Stored);
                continue;
            }
            byte[] data=new byte[(int)entry.Output];int cursor=0;
            foreach(var part in entry.Parts){
                token.ThrowIfCancellationRequested();
                part.Prefix.CopyTo(data,cursor);cursor+=part.Prefix.Length;
                input.Position=part.Offset;
                int left=(int)part.Length;
                while(left>0){
                    token.ThrowIfCancellationRequested();
                    int n=Math.Min(65536,left);input.ReadExactly(data.AsSpan(cursor,n));cursor+=n;left-=n;
                }
            }
            yield return new(path,entry.Name,first.Offset,entry.Stored,data);
        }
    }

    private static DirectoryData ReadDirectory(Stream stream,string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] prefix=new byte[8];stream.ReadExactly(prefix);
        if(!HasSignature(prefix))throw new InvalidDataException("未识别 RPA 表头版本。");
        bool v3=!prefix.AsSpan().SequenceEqual("RPA-2.0 "u8);
        bool v32=prefix.AsSpan().SequenceEqual("RPA-3.2 "u8);
        long index,key;
        if(v32) (index,key)=ReadV32Header(stream);
        else{
            byte[] fields=new byte[v3?26:17];stream.ReadExactly(fields);
            if(fields[^1]!='\n'||(v3&&fields[16]!=' '))throw new InvalidDataException("RPA 表头终止符错误。");
            index=Hex(fields.AsSpan(0,16));key=v3?Hex(fields.AsSpan(17,8)):0;
        }
        long headerSize=stream.Position;
        if(index<headerSize||index>stream.Length-6||stream.Length-index>MaxIndex)throw new InvalidDataException("RPA 压缩目录边界或大小不受支持。");
        stream.Position=index;
        byte[] packed=new byte[(int)(stream.Length-index)];stream.ReadExactly(packed);
        using var zip=new ZLibStream(new MemoryStream(packed),CompressionMode.Decompress);
        using var decoded=new MemoryStream();
        byte[] buffer=new byte[65536];uint a=1,b=0;
        int n;
        while((n=zip.Read(buffer))>0){
            token.ThrowIfCancellationRequested();
            if(decoded.Length+n>MaxIndex)throw new InvalidDataException("RPA 展开目录超过 32 MiB。");
            decoded.Write(buffer,0,n);
            for(int i=0;i<n;i++){a=(a+buffer[i])%65521;b=(b+a)%65521;}
        }
        if((b<<16|a)!=BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(packed.Length-4)))throw new InvalidDataException("RPA 目录 Adler-32 校验失败。");
        var table=new TableReader(decoded.ToArray(),token).Read();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result=new DirectoryData([],[]);int partCount=0;
        foreach(var (name,raw) in table){
            token.ThrowIfCancellationRequested();
            string normalized=name.Replace('\\','/');
            SafeFiles.Child(Path.GetDirectoryName(Path.GetFullPath(path))!,normalized);
            if(!names.Add(normalized))throw new InvalidDataException("RPA 相对路径重名："+normalized);
            if(raw.Count==0 || raw.Count>MaxParts-partCount)throw new InvalidDataException("RPA 分段数量越界。");
            partCount+=raw.Count;long stored=0,output=0;
            var parts=new List<Part>(raw.Count);
            foreach(var part in raw){
                long off=part.Offset^key,size=part.Length^key;
                // Public RPA-3.2 readers count inline prefix bytes in the declared segment length.
                if(v32)size-=part.Prefix.Length;
                if(off<headerSize||off>index||size<0||size>index-off||(!v3&&part.Prefix.Length!=0))throw new InvalidDataException("RPA 分段范围或前缀错误："+normalized);
                checked{stored+=size;output+=size+part.Prefix.Length;}
                parts.Add(new(off,size,part.Prefix));
            }
            if(output>MaxJoined && (parts.Count>1||parts[0].Prefix.Length>0)){
                result.Warnings.Add(normalized+"：分段拼接大小超过 256 MiB。"); continue;
            }
            result.Entries.Add(new(normalized,parts,stored,output));
        }
        return result;
    }

    private static (long Index, long Key) ReadV32Header(Stream input)
    {
        Span<byte> buffer = stackalloc byte[256];
        int length = 0;
        while (true)
        {
            int value = input.ReadByte();
            if (value == '\n') break;
            if (value < 0 || length == buffer.Length)
                throw new InvalidDataException("RPA-3.2 表头缺少换行或长度超限。");
            buffer[length++] = (byte)value;
        }
        if (length < 25 || buffer[16] != ' ')
            throw new InvalidDataException("RPA-3.2 表头目录偏移或分隔符无效。");

        long index = Hex(buffer[..16]);
        ReadOnlySpan<byte> tail = buffer[17..length];
        int separator = tail.IndexOf((byte)' ');
        if (separator < 0) return (index, V32Key(tail));

        // The extended layout has an auxiliary field followed by XOR key fragments.
        if (separator is < 1 or > 8 || tail[^1] == ' ')
            throw new InvalidDataException("RPA-3.2 表头附加字段或密钥分隔无效。");
        _ = Hex(tail[..separator]);
        ReadOnlySpan<byte> fragments = tail[(separator + 1)..];
        long key = 0;
        foreach (Range range in fragments.Split((byte)' '))
            key ^= V32Key(fragments[range]);
        return (index, key);
    }

    private static long V32Key(ReadOnlySpan<byte> field)
    {
        if (field.Length != 8) throw new InvalidDataException("RPA-3.2 表头密钥字段须为 8 位十六进制数。");
        return Hex(field);
    }

    private static long Hex(ReadOnlySpan<byte> field)
    {
        foreach(byte b in field)if(!char.IsAsciiHexDigit((char)b))throw new InvalidDataException("RPA 表头包含无效十六进制字段。");
        if(!long.TryParse(Encoding.ASCII.GetString(field),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out long n)||n<0)
            throw new InvalidDataException("RPA 数值越界。");
        return n;
    }

    private sealed class TableReader(byte[] data,CancellationToken token)
    {
        private static readonly object Mark=new();
        private readonly List<object> stack=[];
        private readonly Dictionary<int,object> memo=[];
        private int pos,frameEnd=-1,ops,parts,materializedPrefixBytes,appendCount;
        private InvalidDataException Invalid(string reason)=>new($"RPA 数据索引 @{pos}：{reason}");
        private ReadOnlySpan<byte> Take(int count)
        {
            int end=frameEnd>=0?frameEnd:data.Length;
            if(count<0 || count>end-pos)throw Invalid("指令截断");
            var value=data.AsSpan(pos,count);pos+=count;return value;
        }
        private int Int32()=>BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private int Byte()=>Take(1)[0];
        private object Pop()
        {
            if(stack.Count==0)throw Invalid("索引栈不完整");
            var value=stack[^1];stack.RemoveAt(stack.Count-1);return value;
        }
        private T Get<T>(object item)=>item is T value?value:throw Invalid("目录项类型不匹配");
        private void Put(int key)
        {
            if(key<0||key>MaxParts||memo.Count>=MaxParts||stack.Count==0||!memo.TryAdd(key,stack[^1]))
                throw Invalid("memo 定义不合法");
        }
        private void Recall(int key)
        {
            if(!memo.TryGetValue(key,out var value)||value is not (long or byte[] or string or Part))throw Invalid("仅允许复用标量或分段值");
            stack.Add(value);
        }
        private int Marker()
        {
            int at=stack.LastIndexOf(Mark);
            if(at<0)throw Invalid("缺少 MARK");
            return at;
        }
        private void Tuple(int count)
        {
            if(count is not (2 or 3)||++parts>MaxParts)throw Invalid("不支持的分段元组");
            byte[] bytes=[];
            if(count==3){
                object obj=Pop();
                bytes=obj switch {
                    byte[] raw=>raw,
                    string text when text.Length<=1048576 && text.All(c=>c<=255)=>LatinPrefix(text),
                    _=>throw Invalid("不支持的前缀类型")
                };
                if(bytes.Length>1048576)throw Invalid("分段前缀太大");
            }
            long length=Get<long>(Pop()),offset=Get<long>(Pop());
            if(length<0||offset<0)throw Invalid("负数长度或偏移");
            stack.Add(new Part(offset,length,bytes));
        }
        private byte[] LatinPrefix(string text)
        {
            if(text.Length>MaxIndex-materializedPrefixBytes)throw Invalid("前缀总量超限");
            materializedPrefixBytes+=text.Length;
            return Encoding.Latin1.GetBytes(text);
        }
        private void AddPart(List<Part> list,object value)
        {
            if(++appendCount>MaxParts)throw Invalid("分段数量过多");
            list.Add(Get<Part>(value));
        }
        private void Pair(Dictionary<string,List<Part>> dict,object key,object value)
        {
            string name=key switch {
                string s when s.Length<=2048=>s, byte[] b when b.Length<=8192=>Utf8.GetString(b),
                _=>throw Invalid("路径名类型或长度不受支持")
            };
            if(dict.Count>=MaxEntries||!dict.TryAdd(name,Get<List<Part>>(value)))throw Invalid("重复键或目录条目过多");
        }

        internal Dictionary<string,List<Part>> Read()
        {
            if(Byte()!=0x80||Byte() is <2 or >5)throw Invalid("仅支持协议 2 至 5 的数据索引");
            while(pos<data.Length){
                if((++ops&2047)==0)token.ThrowIfCancellationRequested();
                if(ops>4000000 || stack.Count>MaxParts)throw Invalid("数据索引复杂度超限");
                if(pos==frameEnd)frameEnd=-1;
                int op=Byte();
                switch(op){
                    case 0x95: // FRAME
                        if(frameEnd>=0)throw Invalid("嵌套 FRAME");
                        long len=BinaryPrimitives.ReadInt64LittleEndian(Take(8));
                        if(len<0||len>data.Length-pos)throw Invalid("FRAME 越界");
                        frameEnd=pos+(int)len;break;
                    case '}':stack.Add(new Dictionary<string,List<Part>>(StringComparer.Ordinal));break;
                    case ']':stack.Add(new List<Part>());break;
                    case '(':stack.Add(Mark);break;
                    case 'K':stack.Add((long)Byte());break;
                    case 'M':stack.Add((long)BinaryPrimitives.ReadUInt16LittleEndian(Take(2)));break;
                    case 'J':stack.Add((long)Int32());break;
                    case 0x8a:case 0x8b:
                        int bytes=op==0x8a?Byte():Int32();
                        if(bytes<0||bytes>8)throw Invalid("大整数超出实现范围");
                        var digits=Take(bytes);long integer=0;
                        if(bytes>0&&(digits[^1]&128)!=0)throw Invalid("有符号整数超出范围");
                        for(int i=0;i<bytes;i++)integer|=(long)digits[i]<<(8*i);
                        stack.Add(integer);break;
                    case 'U':case 'C':case 'T':case 'B':
                        stack.Add(Take(op is 'U' or 'C'?Byte():Int32()).ToArray());break;
                    case 'X':case 0x8c:
                        stack.Add(Utf8.GetString(Take(op=='X'?Int32():Byte())));break;
                    case 0x86:Tuple(2);break;
                    case 0x87:Tuple(3);break;
                    case 't':
                        int mark=Marker();int count=stack.Count-mark-1;
                        if(count is not (2 or 3))throw Invalid("分段元组长度错误");
                        stack.RemoveAt(mark);Tuple(count);break;
                    case 'a':
                        var part=Get<Part>(Pop());if(stack.Count==0)throw Invalid("缺少分段列表");
                        AddPart(Get<List<Part>>(stack[^1]),part);break;
                    case 'e':case 'u':
                        int start=Marker();if(start==0)throw Invalid("缺少容器");
                        if(op=='e'){
                            var list=Get<List<Part>>(stack[start-1]);
                            for(int i=start+1;i<stack.Count;i++)AddPart(list,stack[i]);
                        }else{
                            if((stack.Count-start-1)%2!=0)throw Invalid("字段数量不是偶数");
                            var dict=Get<Dictionary<string,List<Part>>>(stack[start-1]);
                            for(int i=start+1;i<stack.Count;i+=2)Pair(dict,stack[i],stack[i+1]);
                        }
                        stack.RemoveRange(start,stack.Count-start);break;
                    case 's':
                        var val=Pop();var key=Pop();
                        if(stack.Count==0)throw Invalid("缺少目录");
                        Pair(Get<Dictionary<string,List<Part>>>(stack[^1]),key,val);break;
                    case 'q':Put(Byte());break;
                    case 'r':Put(Int32());break;
                    case 0x94:Put(memo.Count);break;
                    case 'h':Recall(Byte());break;
                    case 'j':Recall(Int32());break;
                    case '.':
                        if(pos!=data.Length||stack.Count!=1)throw Invalid("索引末尾不一致");
                        return Get<Dictionary<string,List<Part>>>(stack[0]);
                    default:throw Invalid($"未支持的数据指令 0x{op:X2}");
                }
            }
            throw Invalid("未找到 STOP");
        }
    }
}
