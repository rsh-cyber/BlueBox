using System.IO;
using BlueBox.Core;

internal static partial class YurisScenarioTests
{
    internal static void RunSoundCallers(string root, Action<string, Action> test)
    {
        test("YU-RIS 静态语音经过原生绘图与等待后仅绑定第一条显示", () =>
        {
            var project = Extract(root, "ystb-sound-linear", folder => WriteSoundFixture(folder, calls:
            [
                SoundCallFixture(1, 22, "alpha"),
                new(LoadImage, 2, PushString(0, "still.bmp")),
                new(SoundWait, 3),
                new(NativeString, 4, Word("はじめの台詞。")),
                new(NativeString, 5, Word("次の台詞。")),
                new(End, 6),
            ]));
            ProjectTextService.Run(project);
            Require(project.Lines.Count == 2 &&
                project.Lines[0].VoiceCall is { ByteOffset: 32, Reference: "spoken/alpha.wav" } &&
                project.Lines[0].VoicePaths.Count == 1 && project.Lines[1].VoiceCall is null,
                "单次确证调用只属于同一直线块内的第一条显示。");
        });

        test("YU-RIS 动态参数、多次调用与直线块边界拒绝逐句语音", () =>
        {
            var project = Extract(root, "ystb-sound-barriers", folder => WriteSoundFixture(folder, calls:
            [
                SoundCallFixture(1, 22, "alpha"),
                SoundCallFixture(2, 22, "alpha"),
                new(NativeString, 3, Word("重複しています。")),
                new(SoundGoSub, 4, PushString(0, "es.SND"), new Operand(1, 1, SoundNumber(22)), new Operand(34, 3, SoundScalar(2100, '$'))),
                SoundCallFixture(5, 22, "alpha"),
                new(NativeString, 6, Word("変数があります。")),
                SoundCallFixture(7, 22, "alpha"),
                new(SoundReturnCode, 8, new Operand(0, 0, [])),
                new(NativeString, 9, Word("画面を送りました。")),
                SoundCallFixture(10, 22, "alpha"),
                new(NativeString, 11, Word(" ")),
                new(NativeString, 12, Word("空の表示を越えません。")),
                new(End, 13),
            ]));
            ProjectTextService.Run(project);
            Require(project.Lines.Count == 4 && project.Lines.All(line => line.VoiceCall is null && line.VoicePaths.Count == 0),
                "有歧义或被边界隔开的台词应保持无绑定。");
        });

        test("YU-RIS 只跨越无文本副作用的已核验立绘子程序", () =>
        {
            var project = Extract(root, "ystb-sound-visual", folder => WriteSoundFixture(folder, calls:
            [
                SoundCallFixture(1, 22, "alpha"),
                new(SoundGoSub, 2, PushString(0, "es.SP.X.SET")),
                new(NativeString, 3, Word("自然につながります。")),
                SoundCallFixture(4, 22, "alpha"),
                new(SoundGoSub, 5, PushString(0, "es.SP.Y.SET")),
                new(NativeString, 6, Word("別の表示を伴います。")),
                new(End, 7),
            ]));
            ProjectTextService.Run(project);
            var use = project.Document.ScriptResourceUses?.Single(item => item.Category == "语音");
            Require(project.Lines.Count == 2 && project.Lines[0].VoicePaths.Count == 1 && project.Lines[1].VoiceCall is null &&
                use?.AdditionalSupportingScriptIds?.Any(id => id.EndsWith("/ysbin/yst00004.ybn", StringComparison.Ordinal)) == true,
                "仅可跨越由 YSLB 和无显示副作用字节码证明的立绘调用，并记录辅助脚本。");
        });

        test("YU-RIS 调用脚本改写受保护目录后不沿用启动时语音路径", () =>
        {
            var project = Extract(root, "ystb-sound-mutated-directory", folder => WriteSoundFixture(folder, calls:
            [
                SoundAssign(SoundLet, 1, SoundFolder(1508, 13), PushString(0, "accelerated/").Value),
                SoundCallFixture(2, 22, "alpha"),
                new(NativeString, 3, Word("音声の登録先が変わりました。")),
                new(End, 4),
            ]));
            ProjectTextService.Run(project);
            Require(project.Lines.Single().VoiceCall is null &&
                (project.Document.ScriptResourceUses ?? []).All(use => use.Category != "语音"),
                "可改写声音路由时不得把启动目录当作经过核验的调用路径。");
        });

        test("YU-RIS 缺失普通语音与同逻辑路径的不同载荷拒绝逐句语音", () =>
        {
            var project = Extract(root, "ystb-sound-ambiguous", folder =>
            {
                WriteSoundFixture(folder, calls:
                [
                    SoundCallFixture(1, 22, "only-fast"),
                    new(NativeString, 2, Word("通常速度がありません。")),
                    SoundCallFixture(3, 22, "alpha"),
                    new(NativeString, 4, Word("候補が複数あります。")),
                    new(End, 5),
                ]);
                File.Move(Path.Combine(folder, "resource.data"), Path.Combine(folder, "primary.ypf"));
                byte[] distinct = (byte[])Wave.Clone();
                distinct[^1] ^= 1;
                WriteArchive(folder, ("accelerated/only-fast.wav", Wave), ("spoken/alpha.wav", distinct));
            });
            ProjectTextService.Run(project);
            Require(project.Lines.Count == 2 && project.Lines.All(line => line.VoicePaths.Count == 0) &&
                project.Lines[0].VoiceCall?.Reference == "spoken/only-fast" && project.Lines[0].VoiceStatus == "missing-reference" &&
                project.Lines[1].VoiceCall?.Reference == "spoken/alpha.wav" && project.Lines[1].VoiceStatus == "ambiguous-reference",
                "普通目录无唯一载荷时保持待核，快进音轨不参与逐句绑定。");
        });

        test("YU-RIS 原包暂不可读时保留旧版结果与升级入口", () =>
        {
            var project = Extract(root, "ystb-sound-offline", folder => WriteSoundFixture(folder));
            Require(ProjectTextService.Run(project).Errors.Count == 0, "应先有已保存的文案。");
            project.Document.NativeScenarioRevision = 2;
            DataJson.Save(project.ProjectFile, project.Document);
            string dialogue = project.Document.DialogueHash;
            string source = Path.Combine(project.Document.SourceRoot, "resource.data");
            string unavailable = source + ".offline";
            File.Move(source, unavailable);
            try
            {
                var report = ProjectTextService.Run(project);
                Require(report.Errors.Any(error => error.Contains("原包 SHA-256 核验失败", StringComparison.Ordinal)) &&
                    project.Document.DialogueHash == dialogue && ProjectTextService.NeedsVoiceUpgrade(project),
                    "原包缺失时继续保留原文，此次重整应能重试。");
            }
            finally
            {
                File.Move(unavailable, source);
            }
            Require(ProjectTextService.Run(project).Errors.Count == 0 &&
                project.Document.NativeScenarioRevision == 4 && project.Lines.Single().VoicePaths.Count == 1,
                "原包恢复后应正常升级并补齐语音。");
        });
    }
}
