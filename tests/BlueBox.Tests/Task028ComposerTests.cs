using System.IO;
using System.Text.Json;
using BlueBox.Core;

internal static class Task028ComposerTests
{
    internal static void Run(string root,Action<string,Action> test)
    {
        test("TASK-028 E-mote 直接恒等网格保持仿射的每个 BGRA 像素",()=>
        {
            var sprite=Sprite();
            var before=Render(sprite);
            sprite["meshTransform"]=1;
            Content(sprite)["mesh"]=D(("bp",Controls(0)));
            var after=Render(sprite);
            Require(before is { Width:2,Height:2 } && after!=null && before.OffsetX==after.OffsetX && before.OffsetY==after.OffsetY &&
                before.Bgra.AsSpan().SequenceEqual(after.Bgra),"恒等网格改变了旧仿射像素或原点。");
        });
        test("TASK-028 E-mote 直接曲面与两层透明驱动域合成同一部件",()=>
        {
            var sprite=Sprite();
            sprite["meshTransform"]=1;
            Content(sprite)["mesh"]=D(("bp",Controls(0.5)));
            var plain=Render(sprite);
            var pose=Render(Driver(Driver(sprite)));
            Require(plain is {OffsetX:1,Width:2} && pose is {OffsetX:3,Width:2} && pose.Bgra.SequenceEqual(plain.Bgra),
                "网格自身、近祖先和远祖先应沿物理坐标连续合成。");
        });
        test("TASK-028 E-mote 隐藏中间层不会移除更远的已证实网格驱动",()=>
        {
            var sprite=Sprite();
            var middle=D(("type",2),("inheritMask",0x400000),("children",new object?[]{sprite}));
            Require(Render(Driver(middle)) is {OffsetX:1},"透明继承层丢失了形状网格链。");
        });
        test("TASK-028 E-mote 未声明形状继承的部件不接收祖先网格",()=>
        {
            var sprite=Sprite();
            sprite.Remove("inheritMask");
            Require(Render(Driver(sprite)) is {OffsetX:0},"未证明形状继承的部件被错误扭曲。");
        });
        test("TASK-028 E-mote 离散变量零端点可选帧，非零时刻继续待核",()=>
        {
            var sprite=Sprite();
            var parameter=D(("id","selector"),("enabled",1),("discretization",1),("rangeBegin",0),("rangeEnd",3),("division",3));
            sprite["parameterize"]=parameter;
            Require(Render(sprite) is {Width:2},"零端点的离散控制没有命中实际帧。");
            parameter["rangeBegin"]=-1;
            Require(Render(sprite)==null,"未证明的离散分支应保持待核。");
        });
        test("TASK-028 E-mote 模式 3 乘现有颜色并保留目标 Alpha",()=>
        {
            var shadow=Sprite();
            var source=Sprite();
            Content(shadow)["src"]="src/parts/b";
            Content(shadow)["coord"]=new object?[]{0,0,1};
            Content(shadow)["bm"]=3;
            PgdRaster? RenderLit()=>Compose([source,shadow],texture=>new PgdRaster
            {
                Width=2,Height=2,
                Bgra=texture.Icon=="a"
                    ? [200,100,100,128,0,0,0,0,10,40,100,255,25,45,100,255]
                    : [255,0,128,128,127,0,255,255,0,0,0,0,255,255,255,255]
            }).Raster;
            byte[] expected=[200,50,75,128,0,0,0,0,10,40,100,255,25,45,100,255];
            Require(RenderLit()?.Bgra.SequenceEqual(expected)==true,"模式 3 的预乘颜色、裁边或旧 Alpha 不正确。");
            Content(shadow)["bm"]=1;
            Require(RenderLit()==null,"没有静态验真的其他模式应回退。");
        });
        test("TASK-028 E-mote 未显示的网格不吞掉透明结论，可见子层仍严格拒绝",()=>
        {
            var sprite=Sprite();
            Content(sprite)["opa"]=0;
            var driver=Driver(sprite);
            var content=Content(driver);
            content["opa"]=0;
            ((Dictionary<string,object?>)content["mesh"]!)["cc"]=true;
            var hidden=Compose([driver]);
            Require(hidden is {Raster:null,SkipReason:"默认姿态全透明或没有可见部件。"},
                "不可见部件的未获验证网格影响了透明判定。");
            Content(sprite).Remove("opa");
            sprite["inheritMask"]=0x020003fc;
            var shown=Compose([driver]);
            Require(shown.Raster==null && shown.SkipReason!.Contains("网格坐标",StringComparison.Ordinal),
                "继承未获验证网格的可见子层不得生成预览。");
        });
        test("TASK-028 E-mote 初始化的选择器关掉非默认分支，普通正时刻保持帧继续待核",()=>
        {
            var branch=Sprite();
            var parameter=D(("id","second"),("enabled",1),("rangeBegin",0),("rangeEnd",1),("division",60));
            branch["parameterize"]=parameter;
            Content(branch)["coord"]=new object?[]{2,0,0};
            branch["frameList"]=new object?[]{((object?[])branch["frameList"]!)[0],D(("time",60),("type",0))};
            var selection=D(("selectorControl",new object?[]
            {
                D(("enabled",1),("label","choice"),("optionList",new object?[]
                {
                    D(("label","first"),("onValue",0),("offValue",1)),
                    D(("label","second"),("onValue",0),("offValue",1))
                }))
            }),("transitionControl",new object?[]
            {
                D(("enabled",1),("label","first")),D(("enabled",1),("label","second"))
            }));
            Require(Compose([Sprite(),branch],metadata:selection).Raster is {Width:2},
                "初始化选项没有关闭互斥部件。");
            Require(Compose([Sprite(),branch]).Raster is {Width:4},"无选择器时丢失了归零部件。");
            parameter["rangeBegin"]=-1;
            parameter["rangeEnd"]=0;
            Require(Compose([Sprite(),branch]).Raster==null,"普通保持帧的前序状态未证实。");
        });
        test("TASK-028 TASK-027 模型说明版本升级保留原件与人工整理说明",()=>
        {
            var project=Task027PipelineTests.MakePreviewProject(root,"task028-migrate");
            var meta=project.Assets.Single(asset=>asset.State==PsbResources.ModelMetadataTag);
            string previous=meta.RawPath;
            var legacy=DataJson.Load<PsbModelMetadata>(previous) with
            {PreviewRendererRevision=0,Preview=null,PreviewSkipReason="早期渲染器没有当前姿态"};
            byte[] old=JsonSerializer.SerializeToUtf8Bytes(legacy,DataJson.Options);
            File.WriteAllBytes(previous,old);
            meta.Sha256=SafeFiles.HashFile(previous);
            meta.StoredSize=meta.DecodedSize=old.Length;
            ProjectRepository.WriteAssetIndex(project);
            DataJson.Save(project.ProjectFile,project.Document);
            Require(ProjectOrganizer.Run(project).Issues.Count==0,"未生成旧版本整理目录。");
            string organized=Path.Combine(project.Root,ProjectOrganizer.Folder,DynamicPortraitModels.Category,
                "pose","pose.psb.layers",PsbResources.ModelMetadataFileName);
            File.AppendAllText(organized,"\n ");
            string editedHash=SafeFiles.HashFile(organized);
            var game=new GameScanner().Scan(project.Document.SourceRoot).Candidates.Single(item=>item.EngineId=="kirikiri");
            var upgraded=new ExtractionService().Extract(game,project.Root);
            var updated=upgraded.Assets.Single(asset=>asset.Id==meta.Id);
            Require(updated.RawPath!=previous && File.ReadAllBytes(previous).AsSpan().SequenceEqual(old) &&
                DataJson.Load<PsbModelMetadata>(updated.RawPath).PreviewRendererRevision==PsbPortraitComposer.Revision,
                "旧原件未保留或索引未移至新版本。");
            var organization=ProjectOrganizer.Run(upgraded);
            Require(SafeFiles.HashFile(organized)==editedHash && organization.Issues.Any(issue=>issue.Contains("已有不同内容",StringComparison.Ordinal)),
                "升级覆盖了人工编辑的整理说明。");
            string preview=Path.Combine(Path.GetDirectoryName(organized)!,PsbResources.PreviewImageFileName);
            Require(!File.Exists(preview),"尚未核准的模型不应只更新部分派生文件。");
            File.WriteAllBytes(organized,old);
            var retry=ProjectOrganizer.Run(upgraded);
            Require(retry.Issues.Count==0 && File.Exists(preview) &&
                DataJson.Load<PsbModelMetadata>(organized).PreviewRendererRevision==PsbPortraitComposer.Revision,
                "恢复旧生成文件后，保留的指纹应允许该模型完成升级。");
        });
    }

    private static PgdRaster? Render(Dictionary<string,object?> layer)=>Compose([layer]).Raster;

    private static PsbPortraitResult Compose(object?[] layers,Func<PsbTextureReference,PgdRaster?>? texture=null,
        Dictionary<string,object?>? metadata=null)
    {
        var source=D(("width",2),("height",2),("pixel",true));
        var motion=D(("layer",layers));
        var model=D(("id","motion"),("spec","krkr"),("source",D(("parts",D(("icon",D(("a",source),("b",source))))))),
            ("object",D(("object",D(("motion",D(("pose",motion))))))),("metadata",metadata));
        return PsbPortraitComposer.Compose(model,texture??(_=>new PgdRaster
        {Width=2,Height=2,Bgra=[1,3,220,255,240,3,1,128,5,200,7,192,4,3,2,255]}));
    }
    private static Dictionary<string,object?> Sprite()=>D(("type",0),("inheritMask",0x020007fc),
        ("frameList",new object?[]{Frame(D(("src","src/parts/a")))}));
    private static Dictionary<string,object?> Driver(Dictionary<string,object?> child)=>D(("type",2),
        ("meshTransform",1),("meshSyncChildMask",8),("meshDivision",16),("children",new object?[]{child}),
        ("frameList",new object?[]{Frame(D(("src","blank/8:8:0:0"),("mesh",D(("bp",Controls(0.125))))))}));
    private static object?[] Controls(double x)=>Enumerable.Range(0,16)
        .SelectMany(point=>new object?[]{x+point%4/3d,point/4/3d}).ToArray();
    private static Dictionary<string,object?> Frame(Dictionary<string,object?> content)=>D(("time",0),("type",2),("content",content));
    private static Dictionary<string,object?> Content(Dictionary<string,object?> layer)=>
        (Dictionary<string,object?>)((Dictionary<string,object?>)((object?[])layer["frameList"]!)[0]!)["content"]!;
    private static Dictionary<string,object?> D(params (string Name,object? Value)[] fields)=>
        fields.ToDictionary(field=>field.Name,field=>field.Value,StringComparer.Ordinal);
    private static void Require(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
}
