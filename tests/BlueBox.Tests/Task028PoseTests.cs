using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task028PoseTests
{
    internal static void Run(Action<string,Action> test)
    {
        test("TASK-028 PSB 真实对象编码中的十二万帧只选中所需姿态",()=>
        {
            object?[] layers=new object?[7];
            layers[0]=Sprite();
            for(int i=1;i<layers.Length;i++)
            {
                var frames=new object?[20_001];
                frames[0]=D(("time",0),("type",0));
                Array.Fill(frames,D(("time",30),("type",3),("content",17)),1,20_000);
                layers[i]=D(("type",2),("frameList",frames));
            }
            Require(Compose(layers).Raster is { Width:1,Height:1 },"大帧表应只读时间和当前关闭帧。");
        });
        test("TASK-028 PSB 深层图层结构保留有效的姿态和坐标",()=>
        {
            object layer=Sprite();
            for(int i=0;i<30;i++)layer=D(("type",2),("children",new object?[]{layer}));
            Require(Compose([layer]).Raster is { Width:1,Height:1 },"投影深度预算不能比受验证的真实图层结构更浅。");
        });
        test("TASK-028 PSB 二分选帧保留最后一条相同时间关键帧",()=>
        {
            var sprite=Sprite();
            sprite["frameList"]=new object?[]{Frame(0,1),Frame(0,8),Frame(50,20)};
            Require(Compose([sprite]).Raster is { OffsetX:8 },"相同时间的最终覆盖丢失。");
        });
        test("TASK-028 PSB 未选中关键帧的倒序或非数值仍拒绝",()=>
        {
            foreach(object invalid in new object[]{Frame(10,0),D(("time","invalid"),("type",3))})
            {
                var sprite=Sprite();
                sprite["frameList"]=new object?[]{Frame(0,0),Frame(30,0),invalid};
                Require(Compose([sprite]).Raster==null,"坏时间记录破坏了当前帧的可证明性。");
            }
        });
        test("TASK-028 PSB 帧时间总预算独立于姿态节点预算",()=>
        {
            object?[] layers=new object?[18];
            for(int i=0;i<layers.Length;i++)
                layers[i]=D(("type",2),("frameList",Enumerable.Repeat<object?>(D(("time",5),("type",0)),32_768).ToArray()));
            Require(Compose(layers).SkipReason?.Contains("帧时间",StringComparison.Ordinal)==true,"时间扫描应受累计预算约束。");
        });
    }

    private static PsbPortraitResult Compose(object?[] layers)
    {
        var icon=D(("width",1),("height",1),("pixel",new ChunkReference()));
        var root=D(("id","motion"),("spec","krkr"),("source",D(("p",D(("icon",D(("a",icon))))))),
            ("object",D(("body",D(("motion",D(("pose",D(("layer",layers))))))))));
        var (index,length)=new Fixture().Build(root);
        PsbScenario.ReadResourceIndex(index,length,2,true,CancellationToken.None,out _,out _,out var pose);
        return PsbPortraitComposer.Compose(pose!(),_=>new PgdRaster { Width=1,Height=1,Bgra=[0,0,255,255] });
    }

    private static Dictionary<string,object?> Sprite()=>D(("type",0),("frameList",new object?[]{Frame(0,0)}));
    private static Dictionary<string,object?> Frame(int time,int x)=>D(("time",time),("type",3),
        ("content",D(("src","src/p/a"),("coord",new object?[]{x,0,0}))));
    private static Dictionary<string,object?> D(params (string Name,object? Value)[] fields)=>
        fields.ToDictionary(field=>field.Name,field=>field.Value,StringComparer.Ordinal);
    private static void Require(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    private sealed class ChunkReference;

    // Writes a small independent PSB v2 index. Shared records in a frame table use the same object offset.
    private sealed class Fixture
    {
        private readonly Dictionary<string,int> names=new(StringComparer.Ordinal);
        private readonly Dictionary<string,int> strings=new(StringComparer.Ordinal);

        internal (byte[] Index,int Length) Build(Dictionary<string,object?> root)
        {
            byte[] entries=Value(root);
            byte[] trie=NameTrie();
            using var text=new MemoryStream();
            int[] textOffsets=new int[strings.Count];
            foreach(var (value,id) in strings)
            {
                textOffsets[id]=(int)text.Length;
                text.Write(Encoding.UTF8.GetBytes(value));text.WriteByte(0);
            }
            using var psb=new MemoryStream();
            psb.Position=40;
            int Append(byte[] bytes){int offset=(int)psb.Position;psb.Write(bytes);return offset;}
            int namesAt=Append(trie),stringsAt=Append(Table(textOffsets)),textAt=Append(text.ToArray());
            int offsetsAt=Append(Table([0])),sizesAt=Append(Table([4])),rootAt=Append(entries),pixelsAt=(int)psb.Position;
            byte[] index=psb.ToArray();
            "PSB\0"u8.CopyTo(index);
            BinaryPrimitives.WriteUInt16LittleEndian(index.AsSpan(4),2);
            int[] pointers=[namesAt,stringsAt,textAt,offsetsAt,sizesAt,pixelsAt,rootAt];
            for(int i=0;i<pointers.Length;i++)BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan(12+i*4),pointers[i]);
            return (index,pixelsAt+4);
        }

        private byte[] Value(object? value)
        {
            if(value==null)return [1];
            if(value is int number)return [8,..BitConverter.GetBytes(number)];
            if(value is string text)return [0x18,..BitConverter.GetBytes(Id(strings,text))];
            if(value is ChunkReference)return [0x1c,0,0,0,0];
            if(value is Dictionary<string,object?> fields)
                return Collection(0x21,fields.Keys.Select(name=>Id(names,name)).ToArray(),fields.Values.ToArray());
            return Collection(0x20,null,(object?[])value);
        }

        private byte[] Collection(byte tag,int[]? ids,object?[] values)
        {
            using var objects=new MemoryStream();
            var offsets=new int[values.Length];
            var shared=new Dictionary<object,int>(ReferenceEqualityComparer.Instance);
            for(int i=0;i<values.Length;i++)
            {
                object? value=values[i];
                if(value!=null && shared.TryGetValue(value,out offsets[i]))continue;
                offsets[i]=(int)objects.Length;
                if(value!=null)shared.Add(value,offsets[i]);
                objects.Write(Value(value));
            }
            using var indexed=new MemoryStream();
            indexed.WriteByte(tag);
            if(ids!=null)indexed.Write(Table(ids));
            indexed.Write(Table(offsets));
            objects.Position=0;objects.CopyTo(indexed);
            return indexed.ToArray();
        }

        private byte[] NameTrie()
        {
            var root=new Branch();
            var leaves=new Branch[names.Count];
            foreach(var (key,id) in names)
            {
                var node=root;
                foreach(byte next in Encoding.UTF8.GetBytes(key))node=node.Child(next);
                leaves[id]=node.Child(0);
            }
            var nodes=new List<Branch>{root};
            int available=1;
            for(int i=0;i<nodes.Count;i++)
            {
                var node=nodes[i];
                if(node.Children.Count==0)continue;
                node.Base=available;
                foreach(var (code,child) in node.Children)
                {
                    child.Index=available+code;child.Parent=node.Index;nodes.Add(child);
                }
                available+=node.Children.Keys.Max()+1;
            }
            var bases=new int[available];var parents=new int[available];
            foreach(var node in nodes){bases[node.Index]=node.Base;parents[node.Index]=node.Parent;}
            return [..Table(bases),..Table(parents),..Table(leaves.Select(leaf=>leaf.Index).ToArray())];
        }

        private static int Id(Dictionary<string,int> table,string value)
        {
            if(!table.TryGetValue(value,out int id))table.Add(value,id=table.Count);
            return id;
        }
        private static byte[] Table(int[] rows)
        {
            using var buffer=new MemoryStream();using var writer=new BinaryWriter(buffer);
            writer.Write((byte)16);writer.Write(rows.Length);writer.Write((byte)16);
            foreach(int value in rows)writer.Write(value);
            return buffer.ToArray();
        }
        private sealed class Branch
        {
            internal int Index,Base,Parent;
            internal readonly Dictionary<byte,Branch> Children=[];
            internal Branch Child(byte key)
            {
                if(!Children.TryGetValue(key,out var child))Children.Add(key,child=new());
                return child;
            }
        }
    }
}
