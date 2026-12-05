using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class VoiceViewAudit
{
    internal static int Run(string projects,string output)
    {
        _=DataJson.Japanese;
        var app=new App();app.InitializeComponent();var logs=new List<object>();
        foreach(var dir in Directory.GetDirectories(projects)){
            var p=ProjectRepository.Open(dir);
            var window=new MainWindow(true,Path.Combine(Path.GetDirectoryName(output)!,"界面验收设置.json"));
            try{
                window.DisplaySession(p);
                ((Button)window.FindName("StoryFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var list=(ListBox)window.FindName("StoryList");var rows=list.Items.Cast<DialogueLine>().ToArray();
                foreach(var row in rows){
                    list.SelectedItem=row;
                    string meta=((TextBlock)window.FindName("PreviewMeta")).Text;
                    if(row.VoicePaths.Count>0 && (row.VoiceCall==null || !meta.Contains(row.VoiceCall.Script) ||
                        row.IndexedVoiceEntries.Any(s=>!meta.Contains(s)) || row.VoicePaths.Any(path=>!File.Exists(path))))
                        throw new InvalidDataException("可播放行的详情缺少物理来源");
                    if(row.DisplayPage!=null && !meta.Contains("整页配音"))throw new InvalidDataException("整页配音标记缺失");
                }
                if(rows.Length==0 || rows.Length!=p.Lines.Count)throw new InvalidDataException("原文页签漏行");
                logs.Add(new{p.Document.Title,visible=rows.Length,playable=rows.Count(l=>l.VoicePaths.Count>0),pending=rows.Count(l=>l.VoicePaths.Count==0)});
            }finally{window.Close();}
        }
        DataJson.Save(output,logs);
        return logs.Count==2?0:1;
    }
}
