using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;
namespace BlueBox.Desktop;

public static class DemoData
{
    public static ProjectSession Create(string folder)
    {
        var root = Path.Combine(folder, "合成界面样例"); Directory.CreateDirectory(root);
        var imagePath = Path.Combine(root, "blue-coast.png");
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            var sky = new LinearGradientBrush(Color.FromRgb(211, 232, 255), Color.FromRgb(245, 249, 255), 90);
            d.DrawRectangle(sky, null, new Rect(0, 0, 1000, 620));
            d.DrawEllipse(new SolidColorBrush(Color.FromRgb(255, 218, 133)), null, new Point(785, 145), 65, 65);
            var sea = new StreamGeometry();
            using (var c = sea.Open())
            { c.BeginFigure(new Point(0, 350), true, true); c.BezierTo(new Point(240, 250), new Point(480, 440), new Point(1000, 310), true, false); c.LineTo(new Point(1000, 620), true, false); c.LineTo(new Point(0, 620), true, false); }
            d.DrawGeometry(new SolidColorBrush(Color.FromRgb(78, 147, 231)), null, sea);
            var wave = new StreamGeometry();
            using (var c = wave.Open())
            { c.BeginFigure(new Point(0, 470), true, true); c.BezierTo(new Point(380, 345), new Point(730, 580), new Point(1000, 425), true, false); c.LineTo(new Point(1000, 620), true, false); c.LineTo(new Point(0, 620), true, false); }
            d.DrawGeometry(new SolidColorBrush(Color.FromRgb(35, 97, 193)), null, wave);
            d.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)), null, new Rect(65, 65, 310, 72), 12, 12);
            var text = new FormattedText("BLUEBOX / SAMPLE", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 23, new SolidColorBrush(Color.FromRgb(38, 92, 167)), 1);
            d.DrawText(text, new Point(88, 86));
        }
        var image = new RenderTargetBitmap(1000, 620, 96, 96, PixelFormats.Pbgra32); image.Render(visual);
        ImageTools.SavePng(image, imagePath);
        var voice = Path.Combine(root, "sample-tone.wav"); File.WriteAllBytes(voice, Tone());
        var session = new ProjectSession { Root = root, Document = new() {
            Title = "蓝色海岸 · 界面样例", Engine = "程序生成的测试素材", Status = "界面验证样例",
            Notes = ["此处图像和提示音由程序生成，不是游戏提取结果。", "样例仅验证界面、预览和关联显示。"] } };
        session.Assets.Add(new() { Id = "demo:image", Name = "blue-coast.png", Package = "样例", Kind = "image",
            Category = "背景", RawPath = imagePath, PreviewPath = imagePath, DecodedSize = new FileInfo(imagePath).Length, State = "界面样例" });
        session.Assets.Add(new() { Id = "demo:audio", Name = "sample-tone.wav", Package = "样例", Kind = "audio",
            Category = "提示音", RawPath = voice, DecodedSize = new FileInfo(voice).Length, State = "合成提示音" });
        session.Lines.Add(new() { Id = "DEMO:0001", Speaker = "示例角色", Original = "海风吹过来，今天也从一个文件夹开始吧。",
            VoiceName = "sample-tone", VoiceStatus = "static-resource-reference", VoicePaths = [voice] });
        session.Lines.Add(new() { Id = "DEMO:0002", Kind = "narration", Original = "台词、原语音和资源来源，在同一个项目里保存。",
            VoiceStatus = "no-voice-sentinel" });

        void Layer(string name, bool face)
        {
            var shape = new DrawingVisual();
            using (var d = shape.RenderOpen())
            {
                if (!face) {
                    d.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(62,119,221)), null, new Rect(95,155,170,220), 40,40);
                    d.DrawEllipse(new SolidColorBrush(Color.FromRgb(255,220,187)), null, new Point(180,100),65,75);
                    d.DrawEllipse(new SolidColorBrush(Color.FromRgb(50,66,104)), null, new Point(180,55),65,35);
                } else {
                    d.DrawEllipse(new SolidColorBrush(Color.FromRgb(34,58,102)),null,new Point(158,98),5,7);
                    d.DrawEllipse(new SolidColorBrush(Color.FromRgb(34,58,102)),null,new Point(202,98),5,7);
                    d.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(193,99,116)),null,new Rect(170,123,20,5),2,2);
                }
            }
            var bitmap = new RenderTargetBitmap(360,400,96,96,PixelFormats.Pbgra32); bitmap.Render(shape);
            var file = Path.Combine(root,name); ImageTools.SavePng(bitmap,file);
            session.Assets.Add(new() { Id = "demo:"+name, Name = name, Package = "st", Kind = "image", Category = "立绘",
                RawPath = file, PreviewPath = file, DecodedSize = new FileInfo(file).Length, State = "程序生成的合成测试图层" });
        }
        Layer("sample-body.png",false); Layer("sample-face.png",true);

        string dialogue = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "文本")).FullName, "台词与原语音.jsonl");
        File.WriteAllLines(dialogue, session.Lines.Select(line => JsonSerializer.Serialize(line, DataJson.LineOptions)));
        File.WriteAllLines(Path.Combine(root, "assets.jsonl"), session.Assets.Select(asset => JsonSerializer.Serialize(asset, DataJson.LineOptions)));
        session.Document.DialogueHash = SafeFiles.HashFile(dialogue);
        session.Document.AssetCount = session.Assets.Count;
        session.Document.DialogueCount = session.Lines.Count;
        DataJson.Save(session.ProjectFile, session.Document);
        return session;
    }
    public static byte[] Tone()
    {
        using var output = new MemoryStream(); using var w = new BinaryWriter(output, Encoding.ASCII, true);
        const int samples = 22050; const int rate = 22050;
        w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples * 2);
        for (var i = 0; i < samples; i++) w.Write((short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 2200 * Math.Min(1, (samples - i) / 3000d)));
        return output.ToArray();
    }
}
