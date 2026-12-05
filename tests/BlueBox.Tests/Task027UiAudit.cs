using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task027UiAudit
{
    internal static void RunTests(string root,Action<string,Action> test)
    {
        test("TASK-027 WPF 模型主条目显示已验证 L2 图像和摘要",()=>
        {
            var project=Task027PipelineTests.MakePreviewProject(root,"task027-wpf");
            Require(ProjectOrganizer.Run(project).Issues.Count==0,"样图未整理。");
            var window=new MainWindow(true,Path.Combine(project.Root,"ui-settings.json"));
            try
            {
                window.DisplaySession(project);
                Click(window,"DynamicPortraitFilterButton");
                var list=Control<ListBox>(window,"AssetList");
                var model=list.Items.Cast<AssetRecord>().Single(asset=>asset.DynamicPortraits?.Any(m=>m.Summary!=null)==true);
                list.SelectedItem=model;
                Task022BrowseTests.WaitFor(()=>Control<Image>(window,"PreviewImage").Source!=null,15_000);
                string details=Control<TextBlock>(window,"PreviewMeta").Text;
                Require(Control<TextBox>(window,"TextPreview").Visibility==Visibility.Collapsed &&
                    details.Contains("PSB",StringComparison.Ordinal) && details.Contains("默认姿态预览 2 × 1",StringComparison.Ordinal) &&
                    details.Contains("关联文件 4",StringComparison.Ordinal) && Control<Button>(window,"RevealButton").IsEnabled,
                    "L2 主图及元信息展示不完整。");
            }
            finally{window.Close();}
        });
        test("TASK-027 WPF 已篡改的 L2 图片保留模型文本摘要",()=>
        {
            var project=Task027PipelineTests.MakePreviewProject(root,"task027-wpf-tamper");
            var preview=project.Assets.Single(DynamicPortraitModels.IsGeneratedPreview);
            byte[] bytes=File.ReadAllBytes(preview.RawPath);
            bytes[^1]^=1;
            File.WriteAllBytes(preview.RawPath,bytes);
            var window=new MainWindow(true,Path.Combine(project.Root,"ui-settings.json"));
            try
            {
                window.DisplaySession(project);
                Click(window,"DynamicPortraitFilterButton");
                var list=Control<ListBox>(window,"AssetList");
                var model=list.Items.Cast<AssetRecord>().Single(asset=>asset.DynamicPortraits?.Any(m=>m.Summary!=null)==true);
                list.SelectedItem=model;
                Task022BrowseTests.WaitFor(()=>Control<TextBlock>(window,"PreviewMeta").Text.Contains("完整性核验",StringComparison.Ordinal),15_000);
                Require(Control<Image>(window,"PreviewImage").Source==null &&
                    Control<TextBox>(window,"TextPreview") is { Visibility: Visibility.Visible } text && text.Text.Contains("关联文件 4",StringComparison.Ordinal),
                    "损坏预览未回退到模型摘要。");
            }
            finally{window.Close();}
        });

        test("TASK-027 WPF 拒绝索引指向另一模型的有效 L2 图片",()=>
        {
            var project=Task027PipelineTests.MakePreviewProject(root,"task027-wpf-wrong-model",secondModel:true);
            var primary=project.Assets.Single(asset=>asset.Name=="portraits/pose.psb");
            var other=project.Assets.Single(asset=>asset.Name=="portraits/second.psb");
            var members=primary.DynamicPortraits ?? throw new InvalidDataException("缺少主模型或成员。");
            var member=members.Single();
            members[0]=member with
            {
                Summary=(member.Summary ?? throw new InvalidDataException("缺少主模型摘要。")) with
                    {PreviewAssetId=other.DynamicPortraits!.Single().Summary!.PreviewAssetId}
            };
            ProjectRepository.WriteAssetIndex(project);
            var reopened=ProjectRepository.OpenForBrowse(project.Root);
            var window=new MainWindow(true,Path.Combine(project.Root,"ui-settings.json"));
            try
            {
                window.DisplaySession(reopened);
                Click(window,"DynamicPortraitFilterButton");
                var list=Control<ListBox>(window,"AssetList");
                list.SelectedItem=list.Items.Cast<AssetRecord>().Single(asset=>asset.Id==primary.Id);
                Task022BrowseTests.WaitFor(()=>Control<Image>(window,"PreviewImage").Source!=null ||
                    Control<TextBlock>(window,"PreviewMeta").Text.Contains("无法核对预览来源",StringComparison.Ordinal),15_000);
                Require(Control<Image>(window,"PreviewImage").Source==null && Control<TextBox>(window,"TextPreview").Visibility==Visibility.Visible,
                    "错误地显示了另一模型的预览。");
            }
            finally{window.Close();}
        });

        test("TASK-027 WPF 源模型同长度发生变化时保留摘要",()=>
        {
            var project=Task027PipelineTests.MakePreviewProject(root,"task027-wpf-changed-psb");
            var source=project.Assets.Single(asset=>asset.Name=="portraits/pose.psb");
            byte[] bytes=File.ReadAllBytes(source.RawPath);
            bytes[^8]^=1;
            File.WriteAllBytes(source.RawPath,bytes);
            var window=new MainWindow(true,Path.Combine(project.Root,"ui-settings.json"));
            try
            {
                window.DisplaySession(ProjectRepository.OpenForBrowse(project.Root));
                Click(window,"DynamicPortraitFilterButton");
                var list=Control<ListBox>(window,"AssetList");
                list.SelectedItem=list.Items.Cast<AssetRecord>().Single(asset=>asset.Id==source.Id);
                Task022BrowseTests.WaitFor(()=>Control<Image>(window,"PreviewImage").Source!=null ||
                    Control<TextBlock>(window,"PreviewMeta").Text.Contains("完整性核验",StringComparison.Ordinal),15_000);
                Require(Control<Image>(window,"PreviewImage").Source==null && Control<TextBox>(window,"TextPreview").Visibility==Visibility.Visible,
                    "已变化的模型仍显示原合成图。");
            }
            finally{window.Close();}
        });
    }

    internal static void RunSwitchingTest(string root,Action<string,Action> test)
    {
        test("TASK-028 WPF 快速切换两套已证模型并取消旧预览",()=>
        {
            var project=Task027PipelineTests.MakePreviewProject(root,"task028-wpf-switch",secondModel:true);
            var window=new MainWindow(true,Path.Combine(project.Root,"ui-settings.json"));
            try
            {
                window.Show();
                window.DisplaySession(project);
                Click(window,"DynamicPortraitFilterButton");
                var list=Control<ListBox>(window,"AssetList");
                var models=list.Items.Cast<AssetRecord>().Where(asset=>asset.DynamicPortraits?.Any(m=>m.Summary!=null)==true).ToArray();
                Require(models.Length==2,"缺少切换用的两个模型。");
                VerifyRapidSwitch(window,list,models[0],models[1]);
                list.SelectedItem=models[0];
                Click(window,"NavLibrary");
                Require(window.CurrentSession==null && Control<Image>(window,"PreviewImage").Source==null,
                    "退出项目后仍持有旧模型帧。");
            }
            finally{window.Close();}
        });
    }

    internal static int Run(string projectFolder,string settingsPath,string reportPath,bool verifySwitching=false)
    {
        var app=new App{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var window=new MainWindow(true,settingsPath);
        string failure="";
        double openMs=0,selectMs=0;
        int models=0,rendered=0;
        var checks=new List<string>();
        var displayed=new List<object>();
        try
        {
            window.Show();
            var watch=Stopwatch.StartNew();
            var open=window.OpenProjectAsync(projectFolder);
            Task022BrowseTests.WaitFor(()=>open.IsCompleted,120_000);
            open.GetAwaiter().GetResult();
            openMs=watch.Elapsed.TotalMilliseconds;
            Require(window.CurrentSession!=null && window.CurrentPage==WorkspacePage.Results,"实物项目未重开。");
            Require(Control<Button>(window,"DynamicPortraitFilterButton").Visibility==Visibility.Visible,"动态立绘筛选未显示。");
            checks.Add("openAndDynamicFilter");
            Click(window,"DynamicPortraitFilterButton");
            var list=Control<ListBox>(window,"AssetList");
            var members=list.Items.Cast<AssetRecord>().ToArray();
            var primary=members.Where(asset=>asset.DynamicPortraits?.Any(m=>m.Summary!=null)==true).ToArray();
            models=primary.Length;
            Require(models>0,"未显示任何模型主条目。");
            watch.Restart();
            foreach(var model in primary)
            {
                list.SelectedItem=model;
                var summary=model.DynamicPortraits!.Single(member=>member.Summary!=null).Summary!;
                if(summary.PreviewAssetId!=null)
                {
                    if(verifySwitching)CheckPortrait(window,model);
                    else Task022BrowseTests.WaitFor(()=>Control<Image>(window,"PreviewImage").Source!=null,15_000);
                    rendered++;
                }
                else Require(Control<TextBox>(window,"TextPreview") is { Visibility:Visibility.Visible } box &&
                    box.Text.Contains(summary.Format,StringComparison.Ordinal) &&
                    box.Text.Contains(summary.PreviewSkipReason??"关联文件",StringComparison.Ordinal) &&
                    Control<Image>(window,"PreviewImage").Source==null &&
                    Control<FrameworkElement>(window,"ImageFrame").Visibility!=Visibility.Visible,"实物未呈现完整 L1 回退信息。");
                displayed.Add(new{model.Id,shown=summary.PreviewAssetId!=null,summary.PreviewWidth,summary.PreviewHeight,summary.PreviewSkipReason});
            }
            selectMs=watch.Elapsed.TotalMilliseconds;
            checks.Add("allPrimaryModels");
            if(verifySwitching)
            {
                var completed=primary.Where(asset=>asset.DynamicPortraits!.Any(member=>member.Summary?.PreviewAssetId!=null)).Take(2).ToArray();
                if(completed.Length==2)
                {
                    VerifyRapidSwitch(window,list,completed[0],completed[1]);
                    checks.Add("rapidSwitching");
                }
            }
            var texture=members.First(asset=>asset.Category=="动画纹理" && asset.CanPreview);
            list.SelectedItem=texture;
            Require(Control<Image>(window,"PreviewImage").Source!=null,"图集预览失效。");
            checks.Add("texturePreview");
            Click(window,"NavLibrary");
            Require(window.CurrentSession==null && Control<Image>(window,"PreviewImage").Source==null,"退出项目未释放预览。");
            checks.Add("releaseProject");
        }
        catch(Exception ex){failure=ex.ToString();}
        finally{window.Close();}
        var tested=new[]{typeof(MainWindow).Assembly.Location,typeof(GameScanner).Assembly.Location}
            .ToDictionary(file=>Path.GetFileName(file)!,SafeFiles.HashFile);
        DataJson.Save(reportPath,new{checks,models,rendered,l1Fallback=models-rendered,openMs,selectMs,failure,tested,displayed});
        return failure.Length==0?0:1;
    }

    private static void VerifyRapidSwitch(MainWindow window,ListBox list,AssetRecord first,AssetRecord second)
    {
        list.SelectedItem=first;
        CheckPortrait(window,first);
        var previous=Control<Image>(window,"PreviewImage").Source;
        for(int i=0;i<12;i++)list.SelectedItem=(i&1)==0?first:second;
        CheckPortrait(window,second);
        Require(!ReferenceEquals(previous,Control<Image>(window,"PreviewImage").Source),"连续切换后仍展示旧位图。");
    }

    private static void CheckPortrait(MainWindow window,AssetRecord model)
    {
        var summary=model.DynamicPortraits!.Single(member=>member.Summary!=null).Summary!;
        Task022BrowseTests.WaitFor(()=>Control<Image>(window,"PreviewImage").Source!=null,15_000);
        string text=Control<TextBlock>(window,"PreviewMeta").Text;
        Require(Control<FrameworkElement>(window,"ImageFrame").Visibility==Visibility.Visible &&
            Control<TextBox>(window,"TextPreview").Visibility==Visibility.Collapsed &&
            Control<TextBlock>(window,"PreviewTitle").Text==model.DisplayName &&
            text.Contains($"默认姿态预览 {summary.PreviewWidth} × {summary.PreviewHeight}",StringComparison.Ordinal) &&
            text.Contains($"模型版本 {summary.Version}",StringComparison.Ordinal) && text.Contains("关联文件",StringComparison.Ordinal),
            "主条目的合成位图或模型摘要不完整。");
    }

    private static T Control<T>(MainWindow window,string name) where T:FrameworkElement => (T)window.FindName(name);
    private static void Click(MainWindow window,string name) => Control<Button>(window,name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Require(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
}
