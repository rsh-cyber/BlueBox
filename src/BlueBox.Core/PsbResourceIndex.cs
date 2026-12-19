using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class PsbScenario
{
    internal static List<PsbResourceEntry> ReadResourceIndex(byte[] index,long totalLength,int version,bool includeModel,
        CancellationToken token,out PsbModelMetadata? model,out bool embeddedTextures) =>
        ReadResourceIndex(index,totalLength,version,includeModel,token,out model,out embeddedTextures,out _);

    internal static List<PsbResourceEntry> ReadResourceIndex(byte[] index,long totalLength,int version,bool includeModel,
        CancellationToken token,out PsbModelMetadata? model,out bool embeddedTextures,out Func<IReadOnlyDictionary<string,object?>>? pose) =>
        new Reader(index,token).ReadResourceIndex(totalLength,version,includeModel,out model,out embeddedTextures,out pose);

    internal static bool HasCompleteNameTrie(byte[] bytes,CancellationToken token) =>
        new Reader(bytes,token).HasCompleteNameTrie();

    internal static PimgContainer ReadPimgIndex(byte[] index, Stream input, int version, CancellationToken token) =>
        new Reader(index, token).ReadPimg(input, version);

    private sealed partial class Reader
    {
        private (Table Offsets,Table Lengths,int Base) resourceChunks,extraChunks;
        private long resourceLength;

        internal bool HasCompleteNameTrie()
        {
            int end=data.Length-1;
            if(data[end]!=0x21)return false;
            try
            {
                int at=0;
                bases=Array(ref at,end);
                parents=Array(ref at,end);
                leaves=Array(ref at,end);
                if(at!=end || bases.Count!=parents.Count || leaves.Count==0 || leaves.Count>bases.Count)return false;
                for(int i=0;i<leaves.Count;i++)Key(i);
                return true;
            }
            catch(Exception ex) when(ex is InvalidDataException or System.Text.DecoderFallbackException)
            {
                return false;
            }
        }

        internal List<PsbResourceEntry> ReadResourceIndex(long length,int version,bool includeModel,
            out PsbModelMetadata? model,out bool embeddedTextures,out Func<IReadOnlyDictionary<string,object?>>? pose)
        {
            model=null;
            embeddedTextures=false;
            pose=null;
            var fields=ResourceFields(length,version);
            if(fields.ContainsKey("scenes"))return [];

            List<PsbResourceEntry> entries=[];
            if(fields.TryGetValue("source",out int source) && data[source]==0x21)
            {
                List<PsbModelPart>? parts=includeModel && fields.TryGetValue("id",out int id) && StringAt(id)=="motion"?[]:null;
                embeddedTextures=ReadTextures(source,entries,parts);
                if(parts!=null && entries.Count>0)
                {
                    model=ReadModelMetadata(version,fields,parts);
                    pose=()=>new PoseProjection(this,data,token).Root(fields);
                }
            }
            if(entries.Count==0 && fields.TryGetValue("layers",out int layers) && data[layers]==0x20)
                ReadLayers(layers,fields,entries);
            if(entries.Count==0)
            {
                foreach(var (name,at) in fields)
                {
                    if(Chunk(at) is {} chunk)
                        AddResource(entries,new(name,chunk.Offset,chunk.Length,"stored"));
                }
            }
            if(entries.Select(e=>e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=entries.Count)
                throw Bad("资源名称重复。");
            return entries;
        }

        private Dictionary<string,int> ResourceFields(long length, int version)
        {
            resourceLength=length;
            int minimum=PsbResources.HeaderLength(version);
            int[] pointers=Enumerable.Range(3,7).Select(i=>Header(i*4)).ToArray();
            if(version==4)pointers=[..pointers,Header(44),Header(48),Header(52)];
            int root=ReadTables(pointers,minimum);
            if(pointers[5]!=data.Length || pointers[5]>length)
                throw Bad("资源数据起点与索引边界不符。");
            resourceChunks=ChunkTables(pointers,3,4,5);
            if(version==4)extraChunks=ChunkTables(pointers,7,8,9);
            return Fields(root);
        }

        private Dictionary<string,int> Fields(int obj)
        {
            if(data[obj]!=0x21)throw Bad("预期字典对象。");
            int p=obj+1;
            var ids=Array(ref p,objectEnd);
            var offsets=Array(ref p,objectEnd);
            if(ids.Count!=offsets.Count || ids.Count>65536)throw Bad("字典字段数量超限或不符。");
            Spend(ids.Count);
            var fields=new Dictionary<string,int>(ids.Count,StringComparer.Ordinal);
            for(int i=0;i<ids.Count;i++)
            {
                if(!fields.TryAdd(Key(At(ids,i)),Reference(p,At(offsets,i))))
                    throw Bad("字典字段重复。");
            }
            return fields;
        }

        private (Table,Table,int) ChunkTables(int[] pointers,int offsetsIndex,int lengthsIndex,int dataIndex)
        {
            int offsets=pointers[offsetsIndex],lengths=pointers[lengthsIndex];
            var cp=Array(ref offsets,SectionEnd(offsets,pointers));
            var cl=Array(ref lengths,SectionEnd(lengths,pointers));
            if(cp.Count!=cl.Count)throw Bad("资源位置与长度表项数不符。");
            return (cp,cl,pointers[dataIndex]);
        }

        private (long Offset,int Length)? Chunk(int at) => Chunk(at, out _);

        private (long Offset,int Length)? Chunk(int at, out int index)
        {
            index = -1;
            int tag=data[at];
            bool extra=tag is >=0x22 and <=0x25;
            if(!extra && tag is not (>=0x19 and <=0x1c))return null;
            var table=extra?extraChunks:resourceChunks;
            index=Number(at+1,tag-(extra?0x21:0x18),objectEnd);
            long offset=(long)table.Base+At(table.Offsets,index);
            int length=At(table.Lengths,index);
            if(length<=0 || offset>resourceLength || length>resourceLength-offset)
                throw Bad("资源区段超出容器。");
            return (offset,length);
        }

        private bool ReadTextures(int source,List<PsbResourceEntry> entries,List<PsbModelPart>? parts)
        {
            bool complete=true;
            foreach(var (name,at) in Fields(source))
            {
                if(data[at]!=0x21)continue;
                var group=Fields(at);
                bool declaredAtlas=group.TryGetValue("texture",out int texture) && data[texture]==0x21;
                bool atlas=declaredAtlas && ReadTexture(new(name),texture,entries);
                if(declaredAtlas && !atlas)complete=false;
                string[] variants=[];
                if(group.TryGetValue("icon",out int icons) && data[icons]==0x21)
                {
                    var iconFields=Fields(icons);
                    if(parts!=null)variants=iconFields.Keys.ToArray();
                    foreach(var (icon,location) in iconFields)
                        if(data[location]==0x21 && !ReadTexture(new(name,icon),location,entries) && !atlas)complete=false;
                }
                parts?.Add(new(name,variants));
            }
            return complete;
        }

        private PsbModelMetadata ReadModelMetadata(int version,Dictionary<string,int> fields,List<PsbModelPart> parts)
        {
            var screen=ModelFields(fields,"screenSize");
            var objects=ModelFields(fields,"object");
            var metadata=ModelFields(fields,"metadata");
            List<PsbModelMotion> motions=[];
            List<string> expressions=[];
            foreach(var (group,node) in objects)
            {
                if(data[node]!=0x21)continue;
                foreach(var (name,record) in ModelFields(Fields(node),"motion"))
                {
                    if(data[record]!=0x21)continue;
                    var motion=Fields(record);
                    int layers=ModelLayers(motion);
                    motions.Add(new(group,name,layers,ModelMetric(motion,"lastTime")));
                    if(motions.Count>32768)throw Bad("动作摘要条目数超过上限。");
                }
            }
            foreach(int node in ModelList(metadata,"timelineControl"))
            {
                if(data[node]!=0x21)continue;
                var motion=Fields(node);
                string name=StringField(node,"label");
                if(name.Length==0)continue;
                motions.Add(new("timelineControl",name,0,ModelMetric(motion,"lastTime"),ModelMetric(motion,"diff")==1));
                if(motions.Count>32768)throw Bad("动作摘要条目数超过上限。");
            }
            foreach(int node in ModelList(metadata,"catalog"))
            {
                if(data[node]!=0x21)continue;
                string name=StringField(node,"label");
                if(name.Length>0)expressions.Add(name);
                if(expressions.Count>32768)throw Bad("表情摘要条目数超过上限。");
            }
            return new(version,PositiveDimension(screen,"width"),PositiveDimension(screen,"height"),
                [],parts.ToArray(),motions.ToArray(),expressions.ToArray());
        }

        private Dictionary<string,int> ModelFields(Dictionary<string,int> fields,string name) =>
            fields.TryGetValue(name,out int at) && data[at]==0x21?Fields(at):[];

        private int[] ModelList(Dictionary<string,int> fields,string name) =>
            fields.TryGetValue(name,out int at) && data[at]==0x20?Members(at):[];

        private int? ModelMetric(Dictionary<string,int> fields,string name) =>
            fields.TryGetValue(name,out int at) && data[at] is (>=4 and <=8) or (>=0x1d and <=0x1f)?Metric(at):null;

        private int? PositiveDimension(Dictionary<string,int> fields,string name) =>
            ModelMetric(fields,name) is >0 and var value?value:null;

        private int ModelLayers(Dictionary<string,int> motion)
        {
            int count=0;
            var layers=new Stack<int>(ModelList(motion,"layer"));
            while(layers.TryPop(out int at))
            {
                if(data[at]!=0x21)continue;
                if(++count>32768)throw Bad("图层摘要条目数超过上限。");
                int children=Field(at,"children");
                if(children>=0 && data[children]==0x20)
                    foreach(int child in Members(children))layers.Push(child);
            }
            return count;
        }

        private bool ReadTexture(PsbTextureReference reference,int at,List<PsbResourceEntry> entries)
        {
            var fields=Fields(at);
            if(!fields.TryGetValue("pixel",out int pixel) || Chunk(pixel) is not {} chunk)return false;
            bool icon=reference.Icon!=null;
            string typeKey=icon?"compress":"type";
            var type=fields.TryGetValue(typeKey,out int encoding)?StringAt(encoding):icon?"RGBA8":null;
            if(string.IsNullOrEmpty(type) || type.Length>40)throw Bad("纹理编码字段无效。");
            int width=Metric(fields,"width"),height=Metric(fields,"height");
            int croppedWidth=icon?width:Metric(fields,"truncated_width",width);
            int croppedHeight=icon?height:Metric(fields,"truncated_height",height);
            if(croppedWidth<=0 || croppedWidth>width || croppedHeight<=0 || croppedHeight>height ||
                width>32768 || height>32768 || (long)width*height>PgdDecoder.MaxPixels)
                throw Bad("纹理尺寸或裁切范围无效。");
            AddResource(entries,new(reference.ExportName,chunk.Offset,chunk.Length,type,width,height,croppedWidth,croppedHeight,
                icon?Metric(fields,"originX",0):0,icon?Metric(fields,"originY",0):0,true) { TextureSource=reference });
            return true;
        }

        private void ReadLayers(int list,Dictionary<string,int> fields,List<PsbResourceEntry> entries)
        {
            var used=new HashSet<string>(StringComparer.Ordinal);
            foreach(int at in Members(list))
            {
                if(data[at]!=0x21)continue;
                var layer=Fields(at);
                if(!layer.TryGetValue("layer_id",out int id))continue;
                string idText=StringAt(id)??Metric(id).ToString(System.Globalization.CultureInfo.InvariantCulture);
                string name=idText+".tlg";
                if(!fields.TryGetValue(name,out int record) || Chunk(record) is not {} chunk || !used.Add(name))continue;
                AddResource(entries,new(name,chunk.Offset,chunk.Length,"layer",Width:Metric(layer,"width",0),Height:Metric(layer,"height",0),
                    X:Metric(layer,"left",0),Y:Metric(layer,"top",0)));
            }
            // Root chunks without a matching coordinate record are still independently extractable.
            foreach(var (name,at) in fields)
            {
                if(!used.Contains(name) && Chunk(at) is {} chunk)
                    AddResource(entries,new(name,chunk.Offset,chunk.Length,"stored"));
            }
        }

        private int Metric(Dictionary<string,int> fields,string name,int? fallback=null) =>
            fields.TryGetValue(name,out int at)?Metric(at):fallback??throw Bad("缺少尺寸或位置字段 "+name+"。");

        private int Metric(int at)
        {
            int tag=data[at],available=objectEnd-at-1;
            if(tag is 4 or 0x1d)return 0;
            if(tag is >=5 and <=7)return Number(at+1,tag-4,objectEnd);
            if(tag==8 && available>=4)return BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at+1));
            double n=tag switch
            {
                0x1e when available>=4=>BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(at+1)),
                0x1f when available>=8=>BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(at+1)),
                _=>double.NaN
            };
            if(!double.IsFinite(n) || n<int.MinValue || n>int.MaxValue)throw Bad("尺寸或位置字段无效。");
            return Convert.ToInt32(n);
        }

        private static void AddResource(List<PsbResourceEntry> entries,PsbResourceEntry entry)
        {
            if(entries.Count>=32768)throw Bad("资源条目数超过上限。");
            entries.Add(entry with {Name=CatalogArchives.SafeName(entry.Name)});
        }
    }
}
