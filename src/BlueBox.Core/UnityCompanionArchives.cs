using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static string? UnityLinkerCompanion(string path)=>path.EndsWith("DAT.bytes",StringComparison.OrdinalIgnoreCase)?
        path[..^"DAT.bytes".Length]+"INF.bytes":null;

    private static void ReadUnityBytes(DirectoryReader archive)
    {
        string side=UnityLinkerCompanion(archive.PathName)??throw new InvalidDataException("Unity DAT.bytes 名称不匹配。");
        ProjectOrganizer.CheckPath(archive.Root,side);
        if(!File.Exists(side))throw new InvalidDataException("缺少配套 Unity INF.bytes 目录。");
        using var input=File.OpenRead(side);
        Check(input.Length is >=18 and <=32*1024*1024);
        byte[] encoded=new byte[(int)input.Length];
        input.ReadExactly(encoded);
        foreach(var row in new UnityLinkerIndex(encoded,archive.Cancellation).Entries())
            archive.Add(row.Name,row.Offset,row.Length);
    }

    private static void ReadUnityDsm(DirectoryReader archive)
    {
        var decoded=ScriptPayloads.Decode(archive.PathName,archive.FileName,"DSM/UTAGE",archive.Cancellation);
        if(decoded.Extension!=".txt")throw new InvalidDataException("DSM 的载荷经校验为二进制数据，走脚本文件的原件保留流程。");
        archive.Memory("data.txt",decoded.Data);
    }

    private sealed record UnityLink(string Name,int Offset,int Length);

    // Read the old List<LinkerInfo> wire layout as data. Every recognized class and field has a fixed meaning.
    private sealed class UnityLinkerIndex(byte[] input,CancellationToken token)
    {
        private const string Linker="SpVM.Library.LinkerInfo";
        private const string ListPrefix="System.Collections.Generic.List\u00601[[SpVM.Library.LinkerInfo, Assembly-CSharp";
        private const int ItemLimit=200000,CapacityLimit=400000;
        private static readonly UTF8Encoding Text=new(false,true);

        private enum Field { Items, Count, Version, Name, Offset, Size }
        private sealed record Layout(bool IsList,Field[] Fields);
        private sealed record LinkFields(int Name,int Offset,int Length);
        private sealed record LinkList(int Items,int Count);

        private int pos;
        private readonly HashSet<int> libraries=[];
        private readonly HashSet<int> objects=[];
        private readonly Dictionary<int,Layout> layouts=[];
        private readonly Dictionary<int,LinkFields> items=[];
        private readonly Dictionary<int,int[]> arrays=[];
        private readonly Dictionary<int,string> names=[];
        private readonly Dictionary<int,LinkList> lists=[];

        internal IEnumerable<UnityLink> Entries()
        {
            Check(Byte()==0);
            int root=Id();
            Check(Int()==-1 && Int()==1 && Int()==0);
            for(int code=NextRecord();code!=11;code=NextRecord())
            {
                token.ThrowIfCancellationRequested();
                ReadObject(code,0);
            }
            if(pos!=input.Length || !lists.TryGetValue(root,out var list) ||
                !arrays.TryGetValue(list.Items,out var links) || list.Count>links.Length)
                throw new InvalidDataException("Unity INF.bytes 的根列表或条目槽无效。");

            for(int n=0;n<list.Count;n++)
            {
                token.ThrowIfCancellationRequested();
                if(!items.TryGetValue(links[n],out var link) || !names.TryGetValue(link.Name,out string? name))
                    throw new InvalidDataException("Unity INF.bytes 有未解析的条目或名称引用。");
                yield return new(name,link.Offset,link.Length);
            }
        }

        private int ReadObject(int code,int depth)
        {
            Check(depth<=4);
            int id=Id();
            Check(objects.Count<3*ItemLimit+32 && objects.Add(id));
            switch(code)
            {
                case 4:
                case 5:
                    Layout definition=ReadLayout(code);
                    layouts.Add(id,definition);
                    ReadFields(id,definition,depth);
                    break;
                case 1:
                    if(!layouts.TryGetValue(Id(),out var layout))
                        throw new InvalidDataException("Unity INF.bytes 引用了无效的类布局。");
                    ReadFields(id,layout,depth);
                    break;
                case 6:
                    names.Add(id,TextValue(1024));
                    break;
                case 7:
                case 16:
                    ReadItems(id,code,depth);
                    break;
                default:
                    throw new InvalidDataException("Unity INF.bytes 含有超出 LinkerInfo 布局的记录。");
            }
            return id;
        }

        private Layout ReadLayout(int code)
        {
            string type=TextValue(512);
            bool list=code==4 && type.StartsWith(ListPrefix,StringComparison.Ordinal) &&
                type.Length>ListPrefix.Length && type[ListPrefix.Length] is ',' or ']' && type.EndsWith("]]",StringComparison.Ordinal);
            Check(list || code==5 && type==Linker);
            Check(Int()==3);
            Field[] fields=new Field[3];
            for(int i=0;i<fields.Length;i++)
            {
                string name=TextValue(64);
                fields[i]=(list,name) switch
                {
                    (true,"_items")=>Field.Items,
                    (true,"_size")=>Field.Count,
                    (true,"_version")=>Field.Version,
                    (false,"<name>k__BackingField" or "name")=>Field.Name,
                    (false,"<offset>k__BackingField" or "offset")=>Field.Offset,
                    (false,"<size>k__BackingField" or "size")=>Field.Size,
                    _=>throw new InvalidDataException("Unity INF.bytes 的字段名称与清单类型不符。")
                };
            }
            Check(fields.Distinct().Count()==3);
            Span<byte> kinds=stackalloc byte[3];
            for(int i=0;i<fields.Length;i++)kinds[i]=Byte();
            for(int i=0;i<fields.Length;i++)
            {
                if(fields[i]==Field.Items)
                {
                    Check(kinds[i] is 4 or 5);
                    if(kinds[i]==4)Check(TextValue(64)==Linker+"[]" && libraries.Contains(Id()));
                }
                else if(fields[i]==Field.Name)Check(kinds[i]==1);
                else Check(kinds[i]==0 && Byte()==8);
            }
            if(!list)Check(libraries.Contains(Id()));
            return new(list,fields);
        }

        private void ReadFields(int id, Layout layout,int depth)
        {
            int listSize=-1,listRef=0,name=0,offset=-1,size=-1;
            foreach(Field f in layout.Fields)
            {
                switch(f)
                {
                    case Field.Items: listRef=ReadReference(NextRecord(),depth+1);break;
                    case Field.Count: listSize=Int();break;
                    case Field.Version: Int();break;
                    case Field.Name: name=ReadReference(NextRecord(),depth+1);break;
                    case Field.Offset: offset=Int();break;
                    case Field.Size: size=Int();break;
                }
            }
            if(layout.IsList)
            {
                Check(lists.Count==0 && listRef>0 && listSize is >0 and <=ItemLimit);
                lists.Add(id,new(listRef,listSize));
            }
            else
            {
                Check(items.Count<ItemLimit && name>0 && offset>=0 && size>=0);
                items.Add(id,new(name,offset,size));
            }
        }

        private void ReadItems(int id,int code,int depth)
        {
            if(code==7)Check(Byte()==0 && Int()==1);
            int length=Int();
            Check(arrays.Count==0 && length is >0 and <=CapacityLimit);
            if(code==7)Check(Byte()==4 && TextValue(64)==Linker && libraries.Contains(Id()));
            var result=new int[length];
            int index=0;
            while(index<length)
            {
                token.ThrowIfCancellationRequested();
                int rec=NextRecord();
                if(rec is 10 or 13 or 14)
                {
                    int skip=rec==10?1:rec==13?Byte():Int();
                    Check(skip>0 && skip<=length-index);
                    index+=skip;
                }
                else result[index++]=ReadReference(rec,depth+1);
            }
            Check(arrays.Count==0);
            arrays.Add(id,result);
        }

        private int ReadReference(int code,int depth)=>code==9?Id():ReadObject(code,depth);

        private int NextRecord()
        {
            int code=Byte();
            while(code==12)
            {
                int id=Id();
                string type=TextValue(512);
                Check(type.Split(',')[0]=="Assembly-CSharp" && libraries.Add(id));
                code=Byte();
            }
            return code;
        }

        private byte Byte()
        {
            Check(pos<input.Length);
            return input[pos++];
        }

        private int Int()
        {
            Check(pos<=input.Length-4);
            int n=BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(pos));
            pos+=4;
            return n;
        }

        private int Id()
        {
            int id=Int();
            Check(id>0);
            return id;
        }

        private string TextValue(int maximum)
        {
            int n=0;
            for(int shift=0;shift<21;shift+=7)
            {
                int value=Byte();
                n|=(value&127)<<shift;
                if((value&128)==0)
                {
                    Check(n<=maximum && n<=input.Length-pos);
                    string text=Text.GetString(input,pos,n);
                    pos+=n;
                    return text;
                }
            }
            throw new InvalidDataException("Unity INF.bytes 的字符串长度标记无效。");
        }
    }
}
