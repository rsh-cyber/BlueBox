using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class YurisVoiceUiAudit
{
    // This line was checked against the original WORD operand and its immediately preceding GOSUB.
    private const string SampleScript = "pac/bn.ypf/ysbin/yst00167.ybn";
    private const string SampleId = SampleScript + "#496";
    private const string SampleSpeaker = "キャロル";
    private const string SamplePatchSpeaker = "卡罗尔";
    private const string SampleOriginal = "グロリア。来てくれてありがとう";
    private const string SamplePatch = "葛洛丽亚。谢谢你过来";
    private const string SampleTrack = "voice/CAR_M01_0002.ogg";
    private const string NarrationId = "pac/bn.ypf/ysbin/yst00161.ybn#164";
    private const string NarrationLabel = "旁白 / 系统";

    private sealed record MigrationSnapshot(int Revision, string AssetIndexSha256, int AssetCount,
        string[] LineIds, (string Id, string Script, string Location, int Line)[] PatchPairs);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutGetNumDevs();

    internal static int Run(string projectPath, string reportPath, bool upgrade)
    {
        _ = DataJson.Japanese;
        AppContext.SetSwitch("BlueBox.NoSemantic", true);
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var frame = new DispatcherFrame();
        var verification = Verify(projectPath, Path.GetFullPath(reportPath), upgrade);
        verification.GetAwaiter().OnCompleted(() => frame.Continue = false);
        Dispatcher.PushFrame(frame);
        try
        {
            verification.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task Verify(string projectPath, string reportPath, bool upgrade)
    {
        var window = new MainWindow(true, Path.Combine(Path.GetDirectoryName(reportPath)!, "YU-RIS 界面验收设置.json"));
        try
        {
            await window.OpenProjectAsync(projectPath);
            var project = window.CurrentSession ?? throw new InvalidDataException("窗口没有打开指定项目。");
            MigrationSnapshot? before = null;
            if (upgrade)
            {
                before = Snapshot(project);
                Require(before.Revision == 2 && ProjectTextService.NeedsVoiceUpgrade(project),
                    "旧项目没有进入 YU-RIS 修订 2 的升级入口。");
                var organize = Control<Button>(window, "OrganizedFolderButton");
                Require(organize.IsEnabled && organize.Visibility == Visibility.Visible, "旧项目的整理按钮不可操作。");
                Click(organize);
                await WaitUntil(() => window.CanStartAction, TimeSpan.FromMinutes(15), "等待旧项目整理完成");
                await window.OpenProjectAsync(projectPath);
                var reopened = window.CurrentSession ?? throw new InvalidDataException("窗口没有重新打开已整理的项目。");
                Require(!ReferenceEquals(project, reopened), "项目重新打开后未读取刚保存的索引。");
                project = reopened;
                var after = Snapshot(project);
                Require(after.AssetIndexSha256 == before.AssetIndexSha256 && after.AssetCount == before.AssetCount,
                    "旧项目升级后原件索引发生变化。");
                Require(after.LineIds.SequenceEqual(before.LineIds) && after.PatchPairs.SequenceEqual(before.PatchPairs),
                    "旧项目升级前后的逐段标识或汉化配对不一致。");
                string organizationPath = Path.Combine(project.Root, ProjectOrganizer.Folder, "整理报告.json");
                Require(File.Exists(organizationPath), "整理按钮没有保存整理报告。");
            }
            Require(project.Document.NativeScenarioRevision == 4 && !ProjectTextService.NeedsVoiceUpgrade(project),
                "重新打开的项目缺少已保存的 YU-RIS 修订 3。");

            Click(Control<Button>(window, "StoryFilterButton"));
            var story = Control<ListBox>(window, "StoryList");
            var original = story.Items.Cast<DialogueLine>().ToArray();
            Require(original.Length > 0 && original.Length == project.Lines.Count(line => line.IsStoryText && !line.PatchOnly),
                "原文页签遗漏已解析文案。");
            var sample = original.Single(line => line.Id == SampleId);
            Require(sample.Kind == "dialogue" && sample.Speaker == SampleSpeaker &&
                sample.Original.Contains(SampleOriginal, StringComparison.Ordinal), "样本对白的说话人或原文不一致。");
            var narration = original.Single(line => line.Id == NarrationId);
            Require(narration.Kind == "narration" && narration.Speaker.Length == 0,
                "开篇叙述样本未分类为旁白。");

            var speakers = Control<ComboBox>(window, "SpeakerPicker");
            Require(speakers.Visibility == Visibility.Visible && speakers.Items.Contains(SampleSpeaker), "说话人筛选缺少核验角色。");
            speakers.SelectedItem = NarrationLabel;
            var narrationRows = story.Items.Cast<DialogueLine>().ToArray();
            Require(narrationRows.Contains(narration) && narrationRows.All(line => line.DisplaySpeaker == NarrationLabel),
                "旁白筛选遗漏开篇叙述或混入说话人。");
            speakers.SelectedItem = SampleSpeaker;
            var filtered = story.Items.Cast<DialogueLine>().ToArray();
            Require(filtered.Length > 0 && filtered.Length < original.Length &&
                filtered.Select(line => line.Id).SequenceEqual(original.Where(line => line.Speaker == SampleSpeaker).Select(line => line.Id)),
                "角色筛选混入其他说话人、漏掉当前说话人的台词或改变了原有顺序。");

            story.SelectedItem = sample;
            if (sample.VoiceCall is not { ByteOffset: 0x1EC, Field: StaticScenarioContext.VoiceField } call ||
                call.Script != SampleScript || !call.Operation.Contains("es.SND", StringComparison.Ordinal) ||
                !call.Reference.Equals(SampleTrack, StringComparison.OrdinalIgnoreCase) || sample.VoicePaths.Count != 1)
                throw new InvalidDataException("重开后的样本台词未指向原语速语音及已知字节偏移。");
            string track = sample.VoicePaths[0];
            var asset = project.Assets.Single(item => item.RawPath.Equals(track, StringComparison.OrdinalIgnoreCase));
            string member = (asset.ArchiveMember ?? asset.OriginalName ?? asset.Name).Replace('\\', '/');
            var voiceBox = Control<ComboBox>(window, "VoiceBox");
            var metadata = Control<TextBlock>(window, "PreviewMeta");
            Require(member.Equals(SampleTrack, StringComparison.OrdinalIgnoreCase) && File.Exists(track) &&
                new StaticScenarioEvidence(project, CancellationToken.None).VerifyVoice(sample, asset) &&
                Equals(voiceBox.SelectedItem, track) && metadata.Text.Contains("@0x1EC", StringComparison.Ordinal) &&
                metadata.Text.Contains(call.Operation, StringComparison.Ordinal) && metadata.Text.Contains(call.Reference, StringComparison.Ordinal),
                "试听控件的来源与静态语音证据不一致。");

            var play = Control<Button>(window, "PlayButton");
            var stop = Control<Button>(window, "StopButton");
            var audioStatus = Control<TextBlock>(window, "AudioStatus");
            Require(play.IsEnabled && play.Visibility == Visibility.Visible && stop.IsEnabled, "原语音试听控件不可操作。");
            Click(play);
            await WaitUntil(() => play.IsEnabled, TimeSpan.FromSeconds(30), "等待原语音解码与播放");
            string started = audioStatus.Text;
            uint audioDevices = waveOutGetNumDevs();
            bool played = started == "正在播放：" + Path.GetFileName(track);
            int? decodedWaveBytes = null;
            if (!played && audioDevices == 0 && started.Contains("系统未能播放音频", StringComparison.Ordinal))
            {
                byte[] wave = await Task.Run(() => AudioPreview.DecodeToWave(track));
                Require(wave.Length > 44 && wave.AsSpan().StartsWith("RIFF"u8) &&
                    wave.AsSpan(8).StartsWith("WAVE"u8), "无输出设备时，样本仍须可解码为有效波形。");
                decodedWaveBytes = wave.Length;
            }
            Require(played || decodedWaveBytes.HasValue, "原语音试听失败。" + started);
            Click(stop);
            string stopped = audioStatus.Text;
            Require(stopped == "已停止。", "停止按钮未响应。");

            speakers.SelectedIndex = 0;
            var patchButton = Control<Button>(window, "PatchFilterButton");
            Require(patchButton.Visibility == Visibility.Visible, "汉化版文本页签未启用。");
            Click(patchButton);
            var patchRows = story.Items.Cast<DialogueLine>().ToArray();
            var patched = patchRows.Single(line => line.Id == SampleId);
            var reading = patched.PatchReadings?.Single(item => item.Speaker == SamplePatchSpeaker);
            Require(reading != null && reading.Text.Contains(SamplePatch, StringComparison.Ordinal), "译文样本缺少已核验的中文说话人和句子。");
            story.SelectedIndex = -1;
            story.SelectedItem = patched;
            string text = Control<TextBox>(window, "TextPreview").Text;
            Require(text.Contains("汉化　" + SamplePatchSpeaker + "\n", StringComparison.Ordinal) &&
                text.Contains(SampleOriginal, StringComparison.Ordinal) && text.Contains(SamplePatch, StringComparison.Ordinal),
                "汉化文本详情没有同时显示已解析的中文说话人、译文和原文。");

            DataJson.Save(reportPath, new
            {
                project.Document.NativeScenarioRevision,
                originalRows = original.Length,
                voicedRows = original.Count(line => line.VoicePaths.Count > 0),
                namedSpeakers = original.Select(line => line.Speaker).Where(name => name.Length > 0).Distinct().Count(),
                dialogue = original.Count(line => line.Kind == "dialogue"),
                narration = original.Count(line => line.Kind == "narration"),
                unresolved = original.Count(line => line.Kind == "script-text"),
                patchRows = patchRows.Length,
                patchPairs = patchRows.Count(line => !line.PatchOnly),
                speakerFilter = new { name = SampleSpeaker, rows = filtered.Length, narrationRows = narrationRows.Length },
                sample = new { sample.Id, sample.Speaker, patchSpeaker = SamplePatchSpeaker, call.Operation, call.ByteOffset,
                    call.Reference, assetId = asset.Id, asset.Sha256, started, stopped, played, audioDevices, decodedWaveBytes },
                migration = before == null ? null : new { before.Revision, before.AssetIndexSha256, before.AssetCount,
                    lines = before.LineIds.Length, patchPairs = before.PatchPairs.Length }
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static MigrationSnapshot Snapshot(ProjectSession project) => new(project.Document.NativeScenarioRevision,
        SafeFiles.HashFile(Path.Combine(project.Root, "assets.jsonl")), project.Assets.Count,
        project.Lines.Select(line => line.Id).Order(StringComparer.Ordinal).ToArray(),
        project.Lines.Where(line => !line.PatchOnly).SelectMany(line => (line.PatchReadings ?? [])
            .Select(patch => (line.Id, patch.Script, patch.Location, patch.Line))).Order().ToArray());

    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new InvalidDataException("找不到窗口控件 " + name);

    private static void Click(Button control) => control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitUntil(Func<bool> condition, TimeSpan budget, string stage)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed >= budget) throw new TimeoutException(stage);
            await Task.Delay(25);
        }
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
