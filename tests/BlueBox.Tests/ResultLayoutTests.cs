using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class ResultLayoutTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("资源与文案页在长说明、逐包展开及窗口缩放后均可完整查看前六项", () =>
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "resource-layout")).FullName;
            var session = new ProjectSession { Root = home, Document = new()
                { Title = "长说明项目", Engine = "外部共解", Status = new string('验', 180),
                  OrganizationStatus = "已整理到分类文件夹", CoExtraction = new() } };
            for (int i=0; i<18; ++i)
            {
                string id = $"resource{i:00}.bin";
                session.Assets.Add(new() { Id=id, Name=id, RawPath=Path.Combine(home,id), Kind="other",
                    SourceBinding=new($"archive{i:00}.dat", new string('a',64),"member","fixture") });
                session.Lines.Add(new() { Id=id, Original="示例台词 " + i, Speaker="测试", Kind="dialogue" });
            }
            var w = new MainWindow(true, Path.Combine(home,"settings.json"))
                { WindowStartupLocation=WindowStartupLocation.Manual, Left=-15000, Top=-15000,
                  ShowInTaskbar=false, ShowActivated=false, Width=1320, Height=880 };
            T Find<T>(string name) where T:FrameworkElement => (T)w.FindName(name);
            void Layout()
            {
                w.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(w.UpdateLayout));
                w.UpdateLayout();
            }
            void Six(string name)
            {
                Layout();
                var list=Find<ListBox>(name);
                var viewport=Child<ScrollContentPresenter>(list);
                if(viewport == null || list.Items.Count<6 || list.ActualHeight<=0)
                    throw new Exception($"{name} 没有足够的显示空间，列表高 {list.ActualHeight}，共 {list.Items.Count} 项");
                for(int i=0;i<6;i++)
                {
                    var item=list.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
                    if(item==null || item.ActualHeight<=0 || item.TranslatePoint(new Point(0,0),viewport).Y < -0.5 ||
                       item.TranslatePoint(new Point(0,item.ActualHeight),viewport).Y>viewport.ActualHeight+0.5)
                        throw new Exception($"{w.ActualWidth}×{w.ActualHeight} {name} 第 {i+1} 条未完整显示，视口高 {viewport.ActualHeight}");
                }
            }
            try
            {
                w.Show();
                w.DisplaySession(session);
                Six("AssetList");
                var toggle=Find<ToggleButton>("PackageDetailsToggle");
                var detail=Find<TextBlock>("PackageDetails");
                var scroll=Find<ScrollViewer>("CoverageScroll");
                var summary=Find<TextBlock>("CoverageLabel");
                string original=summary.Text;
                if(!toggle.IsVisible || detail.IsVisible || original.Contains("archive00.dat") ||
                   !original.Contains("已整理到分类文件夹")) throw new Exception("仅逐包内容应默认折叠");
                toggle.IsChecked=true;
                Six("AssetList");
                if(!detail.IsVisible || !detail.Text.Contains("archive17.dat") || scroll.ScrollableHeight<=0 ||
                    scroll.ComputedVerticalScrollBarVisibility!=Visibility.Visible || !summary.IsVisible)
                    throw new Exception("明细不全或无法滚动");
                Layout();
                var content=(FrameworkElement)scroll.Content;
                double y=detail.TranslatePoint(new Point(0,0),content).Y - scroll.VerticalOffset;
                if(y < -1 || y + 18 > scroll.ViewportHeight)
                    throw new Exception($"展开后首行不在说明视口内，高度 {scroll.ViewportHeight}，首行 {y}");
                scroll.ScrollToBottom();
                Layout();
                if(scroll.VerticalOffset<=0) throw new Exception("无法滚到最后一项");
                Find<Button>("StoryFilterButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Six("StoryList");
                foreach (var (width,height) in new[]{(1080,720),(1280,768),(1700,915)})
                {
                    w.Width=width; w.Height=height;
                    Six("StoryList");
                }
                foreach(string id in new[] { "MetaFilterButton", "DynamicPortraitFilterButton", "PatchFilterButton",
                    "RoutePicker", "TranslationLanguagePicker", "SuggestionOnlyBox" })
                    Find<FrameworkElement>(id).Visibility = Visibility.Visible;
                w.Width=1080; w.Height=720;
                Six("StoryList");
                toggle.IsChecked=false;
                Six("StoryList");
                w.CgResumeBanner.Visibility = Visibility.Visible;
                Six("StoryList");
                w.CgResumeBanner.Visibility = Visibility.Collapsed;
                if(detail.IsVisible || !summary.IsVisible || summary.Text!=original || scroll.VerticalOffset!=0)
                    throw new Exception("收起时汇总被隐藏或未回到顶部");
                toggle.IsChecked=true;
                w.DisplaySession(new ProjectSession { Root=home, Document=new() {Title="无外部来源"} });
                Layout();
                if(toggle.IsVisible || detail.IsVisible || detail.Text.Length!=0)
                    throw new Exception("新项目残留旧包信息");
            }
            finally { w.Close(); }
        });
    }

    private static T? Child<T>(DependencyObject node) where T:DependencyObject
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);++i)
        {
            var c=VisualTreeHelper.GetChild(node,i);
            if(c is T match) return match;
            if(Child<T>(c) is { } nested) return nested;
        }
        return null;
    }
}
