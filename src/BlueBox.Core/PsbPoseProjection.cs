using System.Buffers.Binary;
using System.Collections;

namespace BlueBox.Core;

internal interface IPsbFrameTimes
{
    ReadOnlySpan<double> GetFrameTimes();
}

internal static partial class PsbScenario
{
    private sealed partial class Reader
    {
        // Expose only values the pose reader visits. Unselected motions can contain substantial mesh data.
        private sealed class PoseProjection(Reader reader,byte[] data,CancellationToken token)
        {
            private const int MaximumNodes = 200_000;
            // The serialized path has an object and a list per structural layer, plus root and frame records.
            private const int MaximumDepth = 128;
            private const int MaximumArray = 32_768;
            private const int MaximumTimestamps = 500_000;
            private static readonly object Unsupported = new();
            private readonly Dictionary<int,Dictionary<string,int>> dictionaries=[];
            private readonly Dictionary<int,double[]> timelines=[];
            private int visited;
            private int timestamps;

            internal IReadOnlyDictionary<string,object?> Root(Dictionary<string,int> keys) => new PoseMap(this,keys,0);

            private object? Read(int at,int depth,bool meshResource=false)
            {
                token.ThrowIfCancellationRequested();
                if (++visited > MaximumNodes) throw Bad("姿态对象访问次数超过静态读取预算。");
                if (depth > MaximumDepth) throw Bad("姿态序列化深度超过静态读取预算。");
                int tag=data[at];
                if (tag is 0 or 1) return null;
                if (tag is 2 or 3) return tag==3;
                if (tag==4) return 0L;
                if (tag is >=5 and <=12) return ReadSigned(at+1,tag-4);
                if (tag is >=0x15 and <=0x18) return reader.StringAt(at);
                if (tag==0x1d) return 0d;
                if (tag==0x1e) return (double)BinaryPrimitives.ReadSingleLittleEndian(Bytes(at+1,4));
                if (tag==0x1f) return BinaryPrimitives.ReadDoubleLittleEndian(Bytes(at+1,8));
                if (tag==0x21)
                {
                    if(!dictionaries.TryGetValue(at,out var fields))dictionaries.Add(at,fields=reader.Fields(at));
                    return new PoseMap(this,fields,depth);
                }
                if (tag==0x20)
                {
                    int start=at+1;
                    var members=reader.Array(ref start,reader.objectEnd);
                    if(members.Count>MaximumArray)throw Bad("姿态列表超过处理上限。");
                    reader.Spend(members.Count);
                    return new PoseList(this,members,at,start,depth);
                }
                if(meshResource && reader.Chunk(at) is { } resource)
                    return new PsbMeshTransform.Resource(resource.Offset,resource.Length);
                // Texture payloads and unknown encoded values are not scalar pose fields.
                return Unsupported;
            }

            private ReadOnlySpan<byte> Bytes(int at,int size)
            {
                if(size>reader.objectEnd-at)throw Bad("姿态数值超出对象区段。");
                return data.AsSpan(at,size);
            }

            private int MemberAt(Table members,int start,int index) => reader.Reference(start,reader.At(members,index));

            private double[] FrameTimes(Table members,int at,int start)
            {
                if(timelines.TryGetValue(at,out var saved))return saved;
                if(members.Count>MaximumTimestamps-timestamps)throw Bad("帧时间累计扫描超过预算。");
                timestamps+=members.Count;
                var times=new double[members.Count];
                int previousOffset=-1;
                double previous=-1;
                for(int i=0;i<times.Length;i++)
                {
                    token.ThrowIfCancellationRequested();
                    int offset=MemberAt(members,start,i);
                    double time=offset==previousOffset?previous:ReadTime(reader.Field(offset,"time"));
                    if(!double.IsFinite(time) || time is <0 or >1_048_576 || time<previous)
                        throw Bad("关键帧时间无效或倒序。");
                    times[i]=previous=time;
                    previousOffset=offset;
                }
                timelines.Add(at,times);
                return times;
            }

            private double ReadTime(int at)
            {
                if(at<0)throw Bad("关键帧缺少 time 字段。");
                int tag=data[at];
                return tag switch
                {
                    4 or 0x1d => 0,
                    >=5 and <=12 => ReadSigned(at+1,tag-4),
                    0x1e => BinaryPrimitives.ReadSingleLittleEndian(Bytes(at+1,4)),
                    0x1f => BinaryPrimitives.ReadDoubleLittleEndian(Bytes(at+1,8)),
                    _ => throw Bad("关键帧 time 字段不是数值。")
                };
            }

            private long ReadSigned(int at,int width)
            {
                var bytes=Bytes(at,width);
                ulong value=0;
                for(int i=0;i<width;i++)value|=(ulong)bytes[i]<<(8*i);
                int sign=(8-width)*8;
                return (long)(value<<sign)>>sign;
            }

            private sealed class PoseMap(PoseProjection projection,Dictionary<string,int> keys,int depth) : IReadOnlyDictionary<string,object?>
            {
                public int Count => keys.Count;
                public IEnumerable<string> Keys => keys.Keys;
                public IEnumerable<object?> Values => this.Select(row=>row.Value);
                public object? this[string key] => projection.Read(keys[key],depth+1,key=="rawMeshList");
                public bool ContainsKey(string key) => keys.ContainsKey(key);
                public bool TryGetValue(string key,out object? value)
                {
                    if(keys.TryGetValue(key,out int at)){value=projection.Read(at,depth+1,key=="rawMeshList");return true;}
                    value=null;return false;
                }
                public IEnumerator<KeyValuePair<string,object?>> GetEnumerator()
                {
                    foreach(var (key,at) in keys)yield return new(key,projection.Read(at,depth+1,key=="rawMeshList"));
                }
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }

            private sealed class PoseList(PoseProjection projection,Table members,int at,int start,int depth) : IReadOnlyList<object?>,IPsbFrameTimes
            {
                public int Count => members.Count;
                public object? this[int index] => projection.Read(projection.MemberAt(members,start,index),depth+1);
                public ReadOnlySpan<double> GetFrameTimes()=>projection.FrameTimes(members,at,start);
                public IEnumerator<object?> GetEnumerator()
                {
                    for(int i=0;i<Count;i++)yield return this[i];
                }
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }
        }
    }
}
