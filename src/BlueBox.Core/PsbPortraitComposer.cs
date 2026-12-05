using System.Globalization;
using Mesh = BlueBox.Core.PsbMeshTransform;
using Rasterizer = BlueBox.Core.PsbMeshRasterizer;
using PsbList = System.Collections.Generic.IReadOnlyList<object?>;
using PsbMap = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace BlueBox.Core;

internal sealed record PsbPortraitResult(PgdRaster? Raster, string? SkipReason,
    string? ObjectName = null, string? MotionName = null, int LayerCount = 0, int VisibleLayers = 0);

internal readonly record struct PsbTextureReference(string Group,string? Icon=null)
{
    internal string ExportName => Icon==null ? Group : Group+"#"+Icon;
}

// Static Emote reset pose. Schema references: M2's motion editor manual, FreeMote
// StaticMotionPainterCore, and Eluna's documented StepFrame/priority semantics.
internal static class PsbPortraitComposer
{
    internal const int Revision=2;
    private const int MaxSide = 8192, MaxPixels = 8_388_608, MaxDepth = 48, MaxLayers = 1024;
    private const int MaxFrames = 48_000, MaxSourcePixels = 24_000_000, MaxSamples = 32_000_000;
    private const int MaxTriangles = 512_000;
    private const double MaxWorld = 1_048_576;
    private const long LinearInheritance = 0x1fc, OpacityInheritance = 0x400, SkipInheritanceSource = 0x400000;
    private const long KnownInheritance = 0x024007fc;
    private const long KnownContentMask = 0x020a07ff;
    private static readonly int[] DefaultOrder = [0, 3, 2, 1];
    private static readonly HashSet<string> LayerFields = new(StringComparer.Ordinal)
    {
        "type", "label", "metadata", "children", "layer", "frameList", "parameterize", "inheritMask",
        "coordinate", "exportSelf", "groundCorrection", "joinTarget", "objTriPriority", "transformOrder",
        "motionIndependentLayerInherit", "stencilType", "stencilCompositeMaskLayerList",
        "meshTransform", "meshCombine", "meshDivision", "meshSyncChildMask", "meshCombinator", "shape"
    };
    private static readonly HashSet<string> ContentFields = new(StringComparer.Ordinal)
    {
        "mask", "src", "icon", "coord", "ox", "oy", "opa", "bm", "bp", "color",
        "angle", "zoom", "zx", "zy", "fx", "fy", "sx", "sy", "motion", "timeOffset", "mesh", "mbp"
    };

    internal static PsbPortraitResult Compose(PsbMap root,Func<PsbTextureReference,PgdRaster?> getTexture,CancellationToken token=default,
        Func<object,ReadOnlyMemory<byte>?>? combinatorResource=null)
    {
        var composer=new Composer(getTexture,combinatorResource,token);
        try { return composer.Result(composer.Compose(root), null); }
        catch (InvalidDataException error) { return composer.Result(null, error.Message); }
    }

    private sealed class Composer(Func<PsbTextureReference,PgdRaster?> getTexture,Func<object,ReadOnlyMemory<byte>?>? combinatorResource,
        CancellationToken token)
    {
        private PsbMap objects = null!, sources = null!;
        private PsbPoseVariables variables = null!;
        private string? objectName, motionName;
        private int layerCount, framesSeen, sourcePixels, triangles;
        private readonly List<Sprite> sprites = [];
        private readonly Dictionary<PsbTextureReference, PgdRaster> images = [];
        private readonly HashSet<(string Object, string Motion)> motionStack = [];
        private readonly Dictionary<int, MaskBinding> maskBindings = [];
        private readonly Dictionary<int, TrimArtwork> trimArtwork = [];
        private readonly Dictionary<int,int[]> nestedSprites = [];

        internal PsbPortraitResult Result(PgdRaster? raster, string? reason) =>
            new(raster,reason,objectName,motionName,layerCount,sprites.Count(sprite=>sprite.Opacity>0));

        internal PgdRaster Compose(PsbMap root)
        {
            token.ThrowIfCancellationRequested();
            if (Text(root, "id") != "motion" || Text(root, "spec") is not ("krkr" or "win" or "common"))
                throw Bad("模型的平台或对象类型未获静态验证。");
            if (Map(root, "screenSize") is { } screen)
                CheckCanvas(Integer(screen, "width"), Integer(screen, "height"));

            objects = RequireMap(root, "object");
            sources = RequireMap(root, "source");
            var metadata = Map(root, "metadata");
            variables = PsbPoseVariables.Read(metadata);
            var selection = metadata == null ? null : Map(metadata, "base");
            objectName = SelectName(objects, selection, "chara");
            var motions = Motions(objectName);
            motionName = SelectName(motions, selection, "motion");
            VisitMotion(objectName, motionName, Pose.Identity, [], true, 0, 0, [], false);
            if(!sprites.Any(sprite=>sprite.Opacity>0))throw Bad("默认姿态全透明或没有可见部件。");
            if (metadata != null && Flag(metadata, "mirror"))
                throw Bad("默认姿态包含整体镜像设置。");
            return Render(sprites, ResolveMasks(), token);
        }

        private static string SelectName(PsbMap records, PsbMap? selection, string field)
        {
            string? name = selection == null ? null : Text(selection, field);
            if (name is { Length: > 0 } && records.ContainsKey(name))
                return name;
            if (name == null && records.Count == 1)
                return records.Keys.Single();
            throw Bad("无法唯一确定默认动作（metadata.base." + field + "）。");
        }

        private PsbMap Motions(string name) => RequireMap(RequireMap(objects, name), "motion");

        private void VisitMotion(string owner, string name, Pose root, int[] prefix, bool prefixOrdered,
            double time, int depth, PsbList inheritedParameters, bool independent)
        {
            if (depth > MaxDepth || !motionStack.Add((owner, name)))
                throw Bad("动作引用循环或嵌套超过预算。");
            try
            {
                var motion = RequireMap(Motions(owner), name);
                if (Integer(motion, "type", 0) != 0)
                    throw Bad("默认动作包含不支持的类型。");
                time = MotionTime(motion, time);
                var parameters = List(motion, "parameter") ?? inheritedParameters;
                var layers = new List<Layer>();
                CollectLayers(RequireList(motion, "layer"), -1, depth, layers);
                var scope = new MaskScope(layers);
                int[]? order = Priority(motion, layers.Count, time);
                Pose[] parents = new Pose[layers.Count];
                for (int index = 0; index < layers.Count; index++)
                {
                    var layer = layers[index];
                    int rank = order?[index] ?? index;
                    bool ordered = prefixOrdered && (order != null || layers.Count == 1);
                    Pose upstream = layer.Parent < 0 ? root : parents[layer.Parent];
                    parents[index] = upstream.Exported
                        ? VisitLayer(layer, upstream, root, parameters, time, [.. prefix, rank], ordered, independent, scope)
                        : upstream;
                }
            }
            finally { motionStack.Remove((owner, name)); }
        }

        private void CollectLayers(PsbList input, int parent, int depth, List<Layer> output)
        {
            if (depth > MaxDepth || input.Count > MaxLayers - layerCount)
                throw Bad("图层数量或深度超过预算。");
            foreach (object? value in input)
            {
                token.ThrowIfCancellationRequested();
                int id=++layerCount;
                if (id > MaxLayers) throw Bad("图层数量超过预算。");
                var layer = AsMap(value, "layer");
                int index = output.Count;
                var children = List(layer, "children");
                var nestedLayers = List(layer, "layer");
                if (children is { Count: > 0 } && nestedLayers is { Count: > 0 })
                    throw Bad("图层有两种并存的子图层列表，绘制顺序无法验证。");
                var childList=nestedLayers is { Count: > 0 }?nestedLayers:children;
                output.Add(new(layer,parent,depth,id,childList is { Count:>0 }));
                if (childList is { Count: > 0 })
                    CollectLayers(childList, index, depth + 1, output);
            }
        }

        private Pose VisitLayer(Layer layer, Pose upstream, Pose root, PsbList parameters, double time,
            int[] order, bool ordered, bool independent, MaskScope scope)
        {
            var fields = layer.Fields;
            ValidateFields(fields, LayerFields);
            var frames = List(fields, "frameList");
            var frameTime=LayerTime(fields,parameters,time,out string? parameterKey,out bool selectorInitialized);
            var frame=FrameAt(frames,frameTime,selectorInitialized);
            var content = frame.Content;
            long type = Integer(fields, "type", 0);
            bool exported = Flag(fields, "exportSelf", true);
            long inheritance = Integer(fields, "inheritMask", 0);
            if ((inheritance & ~KnownInheritance) != 0)
                throw Bad("图层继承标记未获静态验证。");
            int coordinate = (int)Integer(fields, "coordinate", 0, 0, 1);

            double ownOpacity=content==null?1:Number(content,"opa",255,0,255)/255;
            double inheritedOpacity=(inheritance&OpacityInheritance)!=0?upstream.Opacity:independent?1:root.Opacity;
            double opacity=ownOpacity*inheritedOpacity;
            bool unproven = Flag(fields, "groundCorrection");
            if (content != null) ValidateFields(content, ContentFields);
            long contentMask=content==null?0:Integer(content,"mask",0,0,uint.MaxValue);
            if ((contentMask & ~KnownContentMask) != 0)
                throw Bad("当前帧带有无法验证的字段位掩码。");

            var (dx,dy,dz)=content==null?(0d,0d,0d):Coord(content);
            Matrix linear = upstream.Linear;
            Channels inherited = upstream.Channels;
            if (frames != null)
            {
                Channels own = content == null ? Channels.Identity : Channels.Read(content);
                if(content!=null && Get(content,"coord")!=null && upstream.MeshSync is { } sync)
                {
                    var synced=sync.Apply(dx,dy,dz,own.Angle,own.ZoomX,own.ZoomY,inheritance);
                    (dx,dy,dz)=(synced.X,synced.Y,synced.Z);
                    own=own with {Angle=synced.Angle,ZoomX=synced.ScaleX,ZoomY=synced.ScaleY};
                }
                inherited = own.Combine(upstream.Channels, inheritance);
                int[] transformOrder = TransformOrder(fields);
                linear = (inheritance & LinearInheritance) == LinearInheritance
                    ? upstream.Linear.Then(own.ToMatrix(transformOrder))
                    : independent ? inherited.ToMatrix(transformOrder)
                    : root.Linear.Then(inherited.Combine(root.Channels, inheritance, inverse: true).ToMatrix(transformOrder));
            }

            var (x, y) = upstream.Linear.Apply(dx, upstream.Coordinate == 0 ? dy : dz);
            var pose = new Pose(upstream.X + x, upstream.Y + (upstream.Coordinate == 0 ? y : dy),
                upstream.Z + (upstream.Coordinate == 0 ? dz : y), linear, inherited, opacity, coordinate, exported,
                upstream.Warp,null,upstream.Stencil,upstream.MeshIssue,upstream.Unproven || unproven);
            pose.Validate();

            string? src = content == null ? null : Text(content, "src");
            string? icon = content == null ? null : Text(content, "icon");
            bool active=content!=null && opacity>0;
            bool helper=string.IsNullOrEmpty(src) || (type is 2 or 12 && src=="layout") ||
                src=="blank" || src.StartsWith("blank/",StringComparison.Ordinal);
            bool drawable=active && !helper && type is 0 or 10 or 12;
            bool external=content!=null && !helper && type==3;
            TextureCrop? crop=drawable?Part(content!,src!,icon):null;
            var affine=new Mesh.Affine(linear.A,linear.B,linear.C,linear.D,pose.X,pose.Y);
            var inheritedWarp=(inheritance&0x02000000)!=0?upstream.Warp:default;
            if(content!=null && type==0 && !helper && !layer.HasChildren &&
                contentMask==0x400 && ownOpacity==0 && inheritedOpacity>0)
                trimArtwork.Add(layer.Id,new(fields,content,src!,icon,parameterKey,inheritedWarp,affine,pose,
                    order,ordered,inheritedOpacity));
            Mesh.Layer mesh=default;
            if(active || layer.HasChildren)
            {
                try
                {
                    mesh=Mesh.Resolve(fields,content,parameterKey,LookupVariable,combinatorResource);
                    if(layer.HasChildren || external)
                    {
                        var domain=crop?.MeshDomain;
                        if(mesh.NeedsDomain && mesh.Blank==null && domain==null)
                            throw Bad("参与子层变形的网格缺少驱动域。");
                        pose=pose with {Warp=upstream.Warp.Advance(mesh,affine,domain),MeshSync=mesh.GetSync(domain)};
                    }
                }
                catch(InvalidDataException error) when(!active)
                {
                    // An invisible driver can still affect a visible descendant's shape.
                    pose=pose with {MeshIssue=pose.MeshIssue??error.Message};
                }
            }
            if((active || frames==null && type==12 && opacity>0) &&
                StencilBinding(fields,type,layer.Id,scope,upstream.Stencil) is { } stencil)
            {
                maskBindings.Add(layer.Id,stencil);
                pose=pose with {Stencil=layer.Id};
            }
            if (external && opacity==0)
            {
                // A resolved external-motion layer replaces its inline children even when invisible.
                var reference = Reference(src!, icon, "motion");
                RequireMap(Motions(reference.Group),reference.Name);
                pose = pose with { Exported = false };
            }
            else if (drawable || external)
            {
                if (pose.Unproven) throw Bad("默认姿态包含需运行时定位的图层。");
                if (pose.MeshIssue is {} meshIssue) throw Bad(meshIssue);
                if(crop is {} texture)
                    AddSprite(texture,mesh,inheritedWarp,affine,pose,order,ordered,layer.Id,upstream.Stencil,opacity);
                else if(external)
                {
                    var (owner, name) = Reference(src!, icon, "motion");
                    double childTime = frame.Elapsed + NestedOffset(content!);
                    // An authored composite scope also clips the artwork drawn by its external child motion.
                    if(pose.Stencil is int ownerId && maskBindings[ownerId].DirectSource!=null)
                        throw Bad("跨动作的独立模板遮罩未获静态验证。");
                    int start=sprites.Count;
                    VisitMotion(owner, name, pose, order, ordered, childTime, layer.Depth + 1, parameters,
                        Flag(fields, "motionIndependentLayerInherit"));
                    nestedSprites.Add(layer.Id,sprites.Skip(start).Select(sprite=>sprite.Id).ToArray());
                    pose = pose with { Exported = false };
                }
            }
            else if (active && (type is not (0 or 1 or 2 or 3 or 10 or 12) || !helper && type==2))
                throw Bad("默认姿态需要不支持的图层类型 " + type.ToString(CultureInfo.InvariantCulture) + "。");

            return (inheritance & SkipInheritanceSource) == 0 ? pose : upstream with
            {
                Exported=pose.Exported,Warp=pose.Warp,Stencil=pose.Stencil,MeshIssue=pose.MeshIssue,Unproven=pose.Unproven
            };
        }

        private double? LookupVariable(string key)=>variables.TryGetValue(key,out double value)?value:null;

        private double LayerTime(PsbMap layer, PsbList parameters, double motionTime, out string? parameterKey,out bool selectorInitialized)
        {
            parameterKey=null;
            selectorInitialized=false;
            if (Get(layer, "parameterize") is not { } indexOrParameter) return motionTime;
            PsbMap parameter;
            if (indexOrParameter is PsbMap inline) parameter = inline;
            else
            {
                int index = checked((int)AsInteger(indexOrParameter, "parameterize", 0, MaxLayers));
                if (index >= parameters.Count) throw Bad("默认参数索引超界。");
                parameter = AsMap(parameters[index], "parameter");
            }
            long discrete=Integer(parameter,"discretization",0);
            if(!Flag(parameter,"enabled",true) || discrete is not (0 or 1))
                throw Bad("默认姿态需要无法验证的参数取样。");
            if ((parameterKey=Text(parameter,"id")) is not { Length: > 0 })
                throw Bad("默认参数没有明确的变量标识。");
            double from = Number(parameter, "rangeBegin"), to = Number(parameter, "rangeEnd");
            double division = Number(parameter, "division", minimum: double.Epsilon);
            selectorInitialized=variables.TryGetValue(parameterKey,out double value);
            if (from > value || to < value || from == to) throw Bad("初始变量值不在图层参数的有效范围内。");
            double time=(value-from)*division/(to-from);
            if(discrete==1 && time!=0)throw Bad("离散参数在非零帧的取样方式未获静态验证。");
            return time;
        }

        private static double MotionTime(PsbMap motion, double time)
        {
            if (time < 0 || time > MaxWorld) throw Bad("嵌套动作时间超出范围。");
            double last = Number(motion, "lastTime", 0, minimum: 0);
            if (last == 0)
            {
                if (time > 0) throw Bad("非零时刻的动作缺少可验证的结束时间。");
                return time;
            }
            if (time < last || time == 0) return time;
            double loop = Number(motion, "loopTime", -1, -1, last);
            return loop >= 0 && loop < last ? loop + (time - loop) % (last - loop) : last;
        }

        private (int Selected,int Next,double Start) LocateFrame(PsbList? frames,double time)
        {
            if(frames is IPsbFrameTimes binary)
            {
                var times=binary.GetFrameTimes();
                int low=0,high=times.Length;
                while(low<high)
                {
                    int middle=low+(high-low)/2;
                    if(times[middle]<=time)low=middle+1;
                    else high=middle;
                }
                return (low-1,low<times.Length?low:-1,low>0?times[low-1]:-1);
            }
            if (frames == null) return (-1,-1,-1);
            if (frames.Count > MaxFrames - framesSeen) throw Bad("帧数量超过预算。");
            framesSeen += frames.Count;
            int selected=-1,next=-1;
            double start=-1,previous=-1;
            for(int i=0;i<frames.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var frame = AsMap(frames[i], "frame");
                double current = Number(frame, "time", minimum: 0);
                if (current < previous) throw Bad("关键帧时间倒序。");
                if (current <= time)
                {
                    start = current;
                    selected = i;
                }
                else if(next<0)next=i;
                previous = current;
            }
            return (selected,next,start);
        }

        private Frame FrameAt(PsbList? frames, double time,bool selectorInitialized)
        {
            var (selected,next,start)=LocateFrame(frames,time);
            if(selected<0)return default;
            var frame=AsMap(frames![selected],"frame");
            long type = Integer(frame, "type", 3, 0, 3);
            if (type == 0)
            {
                // The selector applies its authored values before the first sample. An invalid
                // tile has no previously decoded channels to preserve on that initial lookup.
                if (start > 0 && !selectorInitialized) throw Bad("默认姿态位于依赖前序状态的保持帧。");
                return default;
            }
            if (type == 1 && time != start)
                throw Bad("默认姿态需要验证瞬时帧的保持方式。");
            if (type == 3 && time != start && next >=0 && Integer(AsMap(frames[next],"frame"), "type", 3, 0, 3) != 0)
                throw Bad("默认姿态需要在两个关键帧之间插值。");
            return new(RequireMap(frame, "content"), time - start);
        }

        private int[]? Priority(PsbMap motion, int count, double time)
        {
            var frames=List(motion,"priority");
            int selected=LocateFrame(frames,time).Selected;
            if(selected<0)return null;
            var frame=AsMap(frames![selected],"priority frame");
            if (Get(frame, "content") == null) return null;
            var indices = RequireList(frame, "content");
            if (indices.Count != count) throw Bad("priority 绘制顺序不是完整的图层排列。");
            int[] order = new int[count];
            Array.Fill(order, -1);
            // Native emission walks the authored flat, preorder layer indices from the end.
            for (int i = 0; i < count; i++)
            {
                int index = (int)AsInteger(indices[i], "priority 绘制顺序", 0, count - 1);
                if (order[index] >= 0) throw Bad("priority 绘制顺序包含重复图层。");
                order[index] = count - 1 - i;
            }
            return order;
        }

        private static MaskBinding? StencilBinding(PsbMap fields,long layerType,int layerId,MaskScope scope,int? parent)
        {
            int type=(int)Integer(fields,"stencilType",0);
            if(type==0)return null;
            if(type is 1 or 2 && layerType==0)
                return new((PsbStencilRenderer.Phase)type,parent,layerId,scope,[]);
            if(type is not (5 or 6) || layerType!=12)
                throw Bad($"模板遮罩类型 {type} 与图层类型 {layerType} 未获静态验证。");
            var sources=RequireList(fields,"stencilCompositeMaskLayerList");
            if(sources.Count is <1 or >64)throw Bad("复合遮罩源数量无效。");
            var labels=new string[sources.Count];
            for(int i=0;i<labels.Length;i++)
            {
                if(sources[i] is not string {Length:>0 and <=512} name || name.Any(char.IsControl) || name.Trim().Length==0)
                    throw Bad("复合遮罩源标签无效。");
                labels[i]=name.Trim();
            }
            return new((PsbStencilRenderer.Phase)(type&3),parent,null,scope,labels);
        }

        private Dictionary<int,PsbStencilRenderer.Owner> ResolveMasks()
        {
            var resolved=new Dictionary<int,PsbStencilRenderer.Owner>();
            var colors=sprites.ToArray();
            var colorIds=colors.Select(sprite=>sprite.Id).ToHashSet();
            var usedTrims=new HashSet<int>();
            var localReaders=new HashSet<int>();
            foreach(var sprite in colors)
            {
                token.ThrowIfCancellationRequested();
                for(int? cursor=sprite.Stencil;cursor is int id;cursor=maskBindings[id].Parent)
                    if(maskBindings[id].Scope.Owns(sprite.Id))localReaders.Add(id);
            }
            foreach(var sprite in colors)
            {
                for(int? cursor=sprite.Stencil;cursor is int id && !resolved.ContainsKey(id);)
                {
                    token.ThrowIfCancellationRequested();
                    var binding=maskBindings[id];
                    var sources=new HashSet<int>();
                    if(binding.DirectSource is int own && colorIds.Contains(own))sources.Add(own);
                    foreach(string label in binding.Labels)
                    {
                        var source=binding.Scope.Find(label);
                        long type=Integer(source.Fields,"type",0);
                        if(type==0)
                        {
                            if(colorIds.Contains(source.Id))sources.Add(source.Id);
                            // The authored trim frame writes only zero color opacity. The sole
                            // source of an inner composite across a motion still supplies coverage.
                            else if(binding.Phase==PsbStencilRenderer.Phase.Inner && binding.Labels.Length==1 &&
                                !localReaders.Contains(id) && trimArtwork.TryGetValue(source.Id,out var trim))
                            {
                                if(usedTrims.Add(source.Id))AddTrimArtwork(source.Id,trim);
                                sources.Add(source.Id);
                            }
                        }
                        else if(type==3)
                        {
                            if(nestedSprites.TryGetValue(source.Id,out var emissions))sources.UnionWith(emissions);
                        }
                        else throw Bad($"复合遮罩源「{label}」的图层类型 {type} 未获静态验证。");
                    }
                    resolved.Add(id,new(binding.Phase,binding.Parent,sources.ToArray()));
                    cursor=binding.Parent;
                }
            }
            return resolved;
        }

        private void AddTrimArtwork(int id,TrimArtwork trim)
        {
            if(trim.Pose.Unproven)throw Bad("裁切框包含需运行时定位的图层。");
            if(trim.Pose.MeshIssue is {} meshIssue)throw Bad(meshIssue);
            var mesh=Mesh.Resolve(trim.Fields,trim.Content,trim.Parameter,LookupVariable,combinatorResource);
            var crop=Part(trim.Content,trim.Src,trim.Icon);
            AddSprite(crop,mesh,trim.Warp,trim.Affine,trim.Pose,
                trim.Order,trim.Ordered,id,trim.Pose.Stencil,trim.MaskOpacity);
        }

        private TextureCrop Part(PsbMap content,string src,string? namedIcon)
        {
            long blend=Integer(content,"bm",0x10);
            if (blend is not (0 or 3 or 0x10) || Number(content, "bp", 0) != 0 ||
                Get(content, "color") != null)
                throw Bad("默认姿态需要不支持的混合模式或颜色处理。");
            var (part, iconName) = Reference(src, namedIcon, "src");
            var group = Map(sources, part);
            var icons = group == null ? null : Map(group, "icon");
            var icon = icons == null ? null : Map(icons, iconName);
            if (icon == null) throw Bad("缺少被引用的部件纹理：" + src + "。");
            var crop=ReadTexture(group!,icon,part,iconName);
            double ox = Number(content, "ox", 0) + Number(icon, "originX", 0);
            double oy = Number(content, "oy", 0) + Number(icon, "originY", 0);
            var domain=Mesh.Domain.AtOrigin(crop.Width,crop.Height,ox,oy);
            return crop with {Domain=domain,MeshDomain=Mesh.Untrimmed(domain,Map(icon,"clip")),Multiply=blend==3};
        }

        private void AddSprite(TextureCrop crop,Mesh.Layer mesh,Mesh.Chain chain,Mesh.Affine affine,Pose pose,
            int[] order,bool ordered,int id,int? stencil,double maskOpacity)
        {
            if(mesh.Direct is {IsIdentity:false} || chain.HasWarp)
            {
                if(pose.Coordinate!=0)throw Bad("三维坐标平面的可见网格未获静态验证。");
                int minimumDivisions=Math.Max(Math.Max(mesh.DivisionX,mesh.DivisionY),Math.Max(chain.DivisionX,chain.DivisionY));
                var geometry=Rasterizer.Prepare(crop.Width,crop.Height,
                    (x,y)=>Mesh.MapSprite(x,y,crop.Domain,affine,mesh.Direct,chain,crop.MeshDomain),token,minimumDivisions);
                if(geometry.TriangleCount>MaxTriangles-triangles)throw Bad("模型网格三角形数量超过预算。");
                triangles+=geometry.TriangleCount;
                var region=geometry.Bounds;
                sprites.Add(new(id,stencil,crop,default,0,0,pose.Z,pose.Opacity,maskOpacity,
                    new(region.Left,region.Top,region.Right,region.Bottom),order,ordered,geometry));
                return;
            }
            double ox=-crop.Domain.Left,oy=-crop.Domain.Top;
            var (left, top) = pose.Linear.Apply(-ox, -oy);
            left += pose.X;
            top += pose.Y;
            double det = pose.Linear.Determinant;
            if (det == 0) return;
            if (Math.Abs(det) < 1e-12) throw Bad("部件变换接近奇异矩阵。");
            var bounds = Bounds.ForSprite(pose.Linear, left, top, crop.Width, crop.Height);
            sprites.Add(new(id,stencil,crop,pose.Linear.Inverse(det),left,top,pose.Z,pose.Opacity,maskOpacity,bounds,order,ordered,null));
        }

        private TextureCrop ReadTexture(PsbMap group, PsbMap icon, string part, string iconName)
        {
            int width = (int)Integer(icon, "width", minimum: 1, maximum: 32768);
            int height = (int)Integer(icon, "height", minimum: 1, maximum: 32768);
            if (Number(icon, "resolution", 1) != 1)
                throw Bad("部件纹理使用不支持的分辨率缩放。");
            long attr = Integer(icon, "attr", 0);
            if (attr is not (0 or 1)) throw Bad("部件纹理的属性无法静态验证。");
            var atlas = Map(group, "texture");
            bool inline = icon.ContainsKey("pixel");
            if (inline == (atlas != null)) throw Bad("部件纹理的内嵌或图集来源缺失或有歧义。");
            var key = new PsbTextureReference(part,inline ? iconName : null);
            int left = inline ? 0 : (int)Integer(icon, "left", minimum: 0, maximum: 32768);
            int top = inline ? 0 : (int)Integer(icon, "top", minimum: 0, maximum: 32768);
            int expectedWidth = width, expectedHeight = height;
            if (atlas != null)
            {
                int atlasWidth = (int)Integer(atlas, "width", minimum: 1, maximum: 32768);
                int atlasHeight = (int)Integer(atlas, "height", minimum: 1, maximum: 32768);
                expectedWidth = (int)Integer(atlas, "truncated_width", atlasWidth, 1, atlasWidth);
                expectedHeight = (int)Integer(atlas, "truncated_height", atlasHeight, 1, atlasHeight);
            }
            if (left + width > expectedWidth || top + height > expectedHeight)
                throw Bad("部件图集裁切越出纹理边界。");
            if (!images.TryGetValue(key, out var image))
            {
                long pixels = (long)expectedWidth * expectedHeight;
                if (pixels > MaxSourcePixels - sourcePixels) throw Bad("部件源纹理总像素超过预算。");
                image = getTexture(key) ?? throw Bad("无法取得被引用的部件纹理：" + key.ExportName + "。");
                if (image.Width != expectedWidth || image.Height != expectedHeight || image.Bgra.Length != pixels * 4)
                    throw Bad("部件图集裁切所需的纹理尺寸与像素不符。");
                sourcePixels += (int)pixels;
                images.Add(key, image);
            }
            if (image.Width != expectedWidth || image.Height != expectedHeight)
                throw Bad("同一被引用部件纹理存在冲突尺寸。");
            return new(image,left,top,width,height,default,default,false);
        }
    }

    private static (string Group, string Name) Reference(string src, string? icon, string prefix)
    {
        string[] parts = src.Split('/');
        if (parts.Length == 3 && parts[0] == prefix && parts[1].Length > 0 && parts[2].Length > 0 &&
            (icon == null || icon == parts[2]))
            return (parts[1], parts[2]);
        if (parts.Length == 1 && parts[0].Length > 0 && icon is { Length: > 0 } && !icon.Contains('/'))
            return (src, icon);
        throw Bad("默认姿态的动作或部件引用无效：" + src + "。");
    }

    private static double NestedOffset(PsbMap content)
    {
        var nested = Map(content, "motion");
        if (nested == null) return Number(content, "timeOffset", 0);
        if (Integer(nested, "mask", 0) != 0 || Integer(nested, "flags", 0) != 0 ||
            Integer(nested, "dt", 1) != 1 || Number(nested, "dofst", 0) != 0 ||
            Flag(nested, "docmpl") || !string.IsNullOrEmpty(Text(nested, "dtgt")) || Get(content, "timeOffset") != null)
            throw Bad("默认姿态需要嵌套动作的运行时方向或时序计算。");
        return Number(nested, "timeOffset", 0);
    }

    private static int[] TransformOrder(PsbMap fields)
    {
        if (List(fields, "transformOrder") is not { } values) return DefaultOrder;
        if (values.Count != 4) throw Bad("图层 transformOrder 不是有效排列。");
        int visited = 0;
        int[] order = new int[4];
        for (int i = 0; i < order.Length; i++)
        {
            int stage = (int)AsInteger(values[i], "transformOrder", 0, 3);
            if ((visited & (1 << stage)) != 0) throw Bad("图层 transformOrder 重复。");
            visited |= 1 << stage;
            order[i] = stage;
        }
        return order;
    }

    private static (double X, double Y, double Z) Coord(PsbMap content)
    {
        if (List(content, "coord") is not { } values) return (0, 0, 0);
        if (values.Count != 3) throw Bad("图层 coord 不是三个坐标。");
        return (AsNumber(values[0], "coord"), AsNumber(values[1], "coord"), AsNumber(values[2], "coord"));
    }

    private static void ValidateFields(PsbMap map, HashSet<string> known)
    {
        foreach (string field in map.Keys)
            if (!known.Contains(field)) throw Bad("当前图层或帧包含未知字段：" + field + "。");
    }

    private static object? Get(PsbMap map, string field) => map.TryGetValue(field, out var value) ? value : null;
    private static PsbMap? Map(PsbMap map, string field) => Get(map, field) is { } value ? AsMap(value, field) : null;
    private static PsbMap RequireMap(PsbMap map, string field) => Map(map, field) ?? throw Bad("缺少字段：" + field + "。");
    private static PsbMap AsMap(object? value, string field) => value as PsbMap ?? throw Bad("字段应为字典：" + field + "。");
    private static PsbList? List(PsbMap map, string field) => Get(map, field) is { } value
        ? value as PsbList ?? throw Bad("字段应为数组：" + field + "。") : null;
    private static PsbList RequireList(PsbMap map, string field) => List(map, field) ?? throw Bad("缺少列表：" + field + "。");
    private static string? Text(PsbMap map, string field) => Get(map, field) is { } value
        ? value is string { Length: <= 512 } text && !text.Any(char.IsControl) ? text
            : throw Bad("字符串字段无效：" + field + "。") : null;

    private static bool Flag(PsbMap map, string field, bool fallback = false) => Get(map, field) switch
    {
        null => fallback,
        bool flag => flag,
        var value => AsInteger(value, field, 0, 1) != 0
    };

    private static long Integer(PsbMap map, string field, long? fallback = null, long minimum = int.MinValue, long maximum = int.MaxValue) =>
        Get(map, field) is { } value ? AsInteger(value, field, minimum, maximum)
            : fallback ?? throw Bad("缺少数值字段：" + field + "。");

    private static long AsInteger(object? value, string field, long minimum, long maximum)
    {
        double number = AsNumber(value, field, minimum, maximum);
        if (Math.Truncate(number) != number) throw Bad("整数格式无效：" + field + "。");
        return (long)number;
    }

    private static double Number(PsbMap map, string field, double? fallback = null, double minimum = -MaxWorld, double maximum = MaxWorld) =>
        Get(map, field) is { } value ? AsNumber(value, field, minimum, maximum)
            : fallback ?? throw Bad("缺少数值字段：" + field + "。");

    private static double AsNumber(object? value, string field, double minimum = -MaxWorld, double maximum = MaxWorld)
    {
        double result = value switch
        {
            int number => number, long number => number, float number => number, double number => number,
            _ => double.NaN
        };
        if (!double.IsFinite(result) || result < minimum || result > maximum)
            throw Bad("数值字段超出范围或无效：" + field + "。");
        return result;
    }

    private static InvalidDataException Bad(string reason) => new(reason);

    private readonly record struct Layer(PsbMap Fields,int Parent,int Depth,int Id,bool HasChildren);
    private sealed class MaskScope(List<Layer> layers)
    {
        private Dictionary<string,Layer?>? names;
        // CollectLayers assigns this motion one contiguous range before visiting nested motions.
        internal bool Owns(int id)=>layers.Count>0 && id>=layers[0].Id && id<=layers[^1].Id;

        internal Layer Find(string label)
        {
            if(names==null)
            {
                names=new(StringComparer.Ordinal);
                foreach(var layer in layers)
                {
                    string? name=Text(layer.Fields,"label");
                    if(!string.IsNullOrEmpty(name) && !names.TryAdd(name,layer))names[name]=null;
                }
            }
            return names.TryGetValue(label,out var match) && match is {} layerMatch
                ? layerMatch : throw Bad($"复合遮罩的当前动作缺少唯一源图层「{label}」。");
        }
    }
    private sealed record TrimArtwork(PsbMap Fields,PsbMap Content,string Src,string? Icon,string? Parameter,
        Mesh.Chain Warp,Mesh.Affine Affine,Pose Pose,int[] Order,bool Ordered,double MaskOpacity);
    private readonly record struct MaskBinding(PsbStencilRenderer.Phase Phase,int? Parent,int? DirectSource,MaskScope Scope,string[] Labels);
    private readonly record struct Frame(PsbMap? Content, double Elapsed);
    private readonly record struct Pose(double X, double Y, double Z, Matrix Linear, Channels Channels, double Opacity,
        int Coordinate,bool Exported,Mesh.Chain Warp,Mesh.Sync? MeshSync,int? Stencil,string? MeshIssue,bool Unproven)
    {
        internal static readonly Pose Identity = new(0,0,0,Matrix.Identity,Channels.Identity,1,0,true,default,null,null,null,false);

        internal void Validate()
        {
            if (!InRange(X) || !InRange(Y) || !InRange(Z) || !Linear.IsBounded)
                throw Bad("部件变换或坐标超过画布预算。");
        }
    }

    private readonly record struct Channels(bool FlipX, bool FlipY, double Angle, double ZoomX, double ZoomY, double ShearX, double ShearY)
    {
        internal static readonly Channels Identity = new(false, false, 0, 1, 1, 0, 0);

        internal static Channels Read(PsbMap content)
        {
            double zoom = Number(content, "zoom", 1);
            return new(Flag(content, "fx"), Flag(content, "fy"), Number(content, "angle", 0),
                Number(content, "zx", zoom), Number(content, "zy", zoom), Number(content, "sx", 0), Number(content, "sy", 0));
        }

        internal Channels Combine(Channels from, long mask, bool inverse = false)
        {
            double ax = (mask & 0x20) != 0 ? from.ZoomX : 1;
            double ay = (mask & 0x40) != 0 ? from.ZoomY : 1;
            double sign = inverse ? -1 : 1;
            return new(FlipX ^ ((mask & 4) != 0 && from.FlipX), FlipY ^ ((mask & 8) != 0 && from.FlipY),
                Angle + ((mask & 0x10) != 0 ? sign * from.Angle : 0),
                inverse ? ZoomX / ax : ZoomX * ax, inverse ? ZoomY / ay : ZoomY * ay,
                ShearX + ((mask & 0x80) != 0 ? sign * from.ShearX : 0),
                ShearY + ((mask & 0x100) != 0 ? sign * from.ShearY : 0));
        }

        internal Matrix ToMatrix(int[] order)
        {
            var radians = Math.IEEERemainder(Angle, 360) * (Math.PI / 180);
            var (sin, cos) = Math.SinCos(radians);
            Matrix result = Matrix.Identity;
            foreach (int stage in order)
            {
                Matrix transform = stage switch
                {
                    0 => new(FlipX ? -1 : 1, 0, 0, FlipY ? -1 : 1),
                    1 => new(cos, -sin, sin, cos),
                    2 => new(ZoomX, 0, 0, ZoomY),
                    _ => new(1, ShearX, ShearY, 1)
                };
                result = transform.Then(result);
            }
            return result;
        }
    }

    private readonly record struct Matrix(double A, double B, double C, double D)
    {
        internal static readonly Matrix Identity = new(1, 0, 0, 1);
        internal bool IsBounded => InRange(A) && InRange(B) && InRange(C) && InRange(D);
        internal double Determinant => A * D - B * C;
        internal Matrix Inverse(double det) => new(D / det, -B / det, -C / det, A / det);
        internal (double X, double Y) Apply(double x, double y) => (A * x + B * y, C * x + D * y);
        internal Matrix Then(Matrix local) => new(A * local.A + B * local.C, A * local.B + B * local.D,
            C * local.A + D * local.C, C * local.B + D * local.D);
    }

    private readonly record struct TextureCrop(PgdRaster Image,int Left,int Top,int Width,int Height,
        Mesh.Domain Domain,Mesh.Domain MeshDomain,bool Multiply);
    private sealed record Sprite(int Id,int? Stencil,TextureCrop Texture,Matrix Inverse,double X,double Y,double Z,double Opacity,double MaskOpacity,
        Bounds Bounds,int[] Order,bool Ordered,Rasterizer.Geometry? Geometry);

    private static bool InRange(double number) => double.IsFinite(number) && Math.Abs(number) <= MaxWorld;

    private readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
        internal Bounds Union(Bounds other) => new(Math.Min(Left, other.Left), Math.Min(Top, other.Top),
            Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
        internal bool Intersects(Bounds other) => Left < other.Right && other.Left < Right && Top < other.Bottom && other.Top < Bottom;

        internal static Bounds ForSprite(Matrix matrix, double x, double y, int width, int height)
        {
            var (rightX, rightY) = matrix.Apply(width, 0);
            var (downX, downY) = matrix.Apply(0, height);
            double left = x + Math.Min(rightX, 0) + Math.Min(downX, 0);
            double top = y + Math.Min(rightY, 0) + Math.Min(downY, 0);
            double right = x + Math.Max(rightX, 0) + Math.Max(downX, 0);
            double bottom = y + Math.Max(rightY, 0) + Math.Max(downY, 0);
            if (!InRange(left) || !InRange(top) || !InRange(right) || !InRange(bottom))
                throw Bad("部件超出画布坐标预算。");
            return new((int)Math.Floor(left), (int)Math.Floor(top), (int)Math.Ceiling(right), (int)Math.Ceiling(bottom));
        }
    }

    private static void CheckCanvas(long width, long height)
    {
        if (width < 1 || height < 1 || width > MaxSide || height > MaxSide || width * height > MaxPixels)
            throw Bad("默认姿态画布尺寸超过预算或无效。");
    }

    private static PgdRaster Render(List<Sprite> sprites,IReadOnlyDictionary<int,PsbStencilRenderer.Owner> owners,CancellationToken token)
    {
        var colors=sprites.Where(sprite=>sprite.Opacity>0).ToArray();
        Array.Sort(colors,CompareSprites);
        var canvas=colors[0].Bounds;
        long samples = 0;
        foreach(var sprite in sprites)
        {
            token.ThrowIfCancellationRequested();
            samples += RasterWork(sprite);
            if (samples > MaxSamples) throw Bad("部件采样数量超过预算。");
        }
        for(int i=0;i<colors.Length;i++)
        {
            var sprite=colors[i];
            canvas=canvas.Union(sprite.Bounds);
            for(int j=i-1;j>=0 && sprite.Z==colors[j].Z;j--)
                if((!sprite.Ordered || !colors[j].Ordered) && sprite.Bounds.Intersects(colors[j].Bounds))
                    throw Bad("同深度图层有重叠但缺少明确的绘制顺序。");
        }
        CheckCanvas(canvas.Width, canvas.Height);

        // Retain 16-bit premultiplied channels across the full source-over stack.
        // Decoded textures and the PNG output both use straight-alpha BGRA.
        var pixels = new ushort[canvas.Width * canvas.Height * 4];
        var byId=sprites.ToDictionary(sprite=>sprite.Id);
        var maskBounds=sprites.ToDictionary(sprite=>sprite.Id,sprite=>new PsbStencilRenderer.Bounds(
            sprite.Bounds.Left,sprite.Bounds.Top,sprite.Bounds.Right,sprite.Bounds.Bottom));
        var masks=new PsbStencilRenderer(owners,maskBounds,(id,visit)=>
        {
            var source=byId[id];
            Rasterize(source,(x,y,u,v)=>visit(x,y,Sample(source,u,v,source.MaskOpacity).Alpha),token);
        },token,id=>RasterWork(byId[id]));
        Bounds? visible = null;
        foreach(var sprite in colors)
        {
            var mask=masks.MaskFor(sprite.Stencil);
            Rasterize(sprite,(x,y,u,v)=>
            {
                if(mask!=null && !mask.Contains(x,y))return;
                int at=((y-canvas.Top)*canvas.Width+x-canvas.Left)*4;
                var sample=Sample(sprite,u,v,sprite.Opacity);
                if(sprite.Texture.Multiply)
                {
                    ApplyMultiply(pixels,at,sample);
                }
                else if(Rasterizer.SourceOver(pixels,at,sample))
                {
                    var pixel=new Bounds(x,y,x+1,y+1);
                    visible=visible?.Union(pixel)??pixel;
                }
            },token);
        }
        if (visible is not { } region) throw Bad("默认姿态的合成像素全透明。");
        return CropToBgra(pixels, canvas, region, token);
    }

    private static void ApplyMultiply(ushort[] pixels,int at,Rasterizer.Pixel source)
    {
        // Eluna mode 3 uses Dst and OneMinusSrcAlpha for premultiplied RGB, and
        // Zero and One for alpha. It cannot extend the visible bounds.
        if(source.Alpha<=0.003 || pixels[at+3]==0)return;
        double retain=1-source.Alpha;
        pixels[at]=(ushort)(pixels[at]*(retain+source.Blue/ushort.MaxValue)+0.5);
        pixels[at+1]=(ushort)(pixels[at+1]*(retain+source.Green/ushort.MaxValue)+0.5);
        pixels[at+2]=(ushort)(pixels[at+2]*(retain+source.Red/ushort.MaxValue)+0.5);
    }

    private static int CompareSprites(Sprite first, Sprite second)
    {
        int depth = first.Z.CompareTo(second.Z);
        if (depth != 0) return depth;
        for (int i = 0; i < Math.Min(first.Order.Length, second.Order.Length); i++)
        {
            int comparison = first.Order[i].CompareTo(second.Order[i]);
            if (comparison != 0) return comparison;
        }
        return first.Order.Length.CompareTo(second.Order.Length);
    }

    private static Rasterizer.Pixel Sample(Sprite sprite,double u,double v,double opacity)
    {
        var crop=sprite.Texture;
        return Rasterizer.Sample(crop.Image,crop.Left,crop.Top,crop.Width,crop.Height,u,v,opacity);
    }

    private static long RasterWork(Sprite sprite)=>
        sprite.Geometry?.SampleBudget??(long)sprite.Bounds.Width*sprite.Bounds.Height;

    private static void Rasterize(Sprite sprite,Action<int,int,double,double> visit,CancellationToken token)
    {
        if(sprite.Geometry is {} warped)
        {
            Rasterizer.Rasterize(warped,visit,token);
            return;
        }
        var crop=sprite.Texture;
        for(int y=sprite.Bounds.Top;y<sprite.Bounds.Bottom;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=sprite.Bounds.Left;x<sprite.Bounds.Right;x++)
            {
                var (u,v)=sprite.Inverse.Apply(x+0.5-sprite.X,y+0.5-sprite.Y);
                if(u>=0 && u<crop.Width && v>=0 && v<crop.Height)visit(x,y,u,v);
            }
        }
    }

    private static PgdRaster CropToBgra(ushort[] pixels, Bounds canvas, Bounds region, CancellationToken token)
    {
        var bgra = new byte[region.Width * region.Height * 4];
        for (int y = 0; y < region.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int source = ((region.Top - canvas.Top + y) * canvas.Width + region.Left - canvas.Left) * 4;
            int target = y * region.Width * 4;
            for (int x = 0; x < region.Width; x++, source += 4, target += 4)
            {
                int alpha = pixels[source + 3];
                if (alpha < 129) continue;
                for (int c = 0; c < 3; c++)
                    bgra[target + c] = (byte)Math.Min(255, (pixels[source + c] * 255 + alpha / 2) / alpha);
                bgra[target + 3] = (byte)((alpha * 255 + 32767) / 65535);
            }
        }
        return new() { Width = region.Width, Height = region.Height, OffsetX = region.Left, OffsetY = region.Top, Bgra = bgra };
    }
}
