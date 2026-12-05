using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Xp3MountedPatchTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("虚拟根目录 patch.xp3 使用真实音轨锚点对照原版", () =>
        {
            var project = Extract(root, "虚拟补丁", "patch.xp3");
            var proof = project.Document.PatchDistributions?.SingleOrDefault();
            if (proof?.Package != "language-support.xp3" || proof.Document != proof.Package || Paired(project) != 2 ||
                project.Lines.Count(l => l.PatchOnly) != 1 ||
                project.Lines.Where(l => !l.PatchOnly && l.PatchReadings?.Count > 0).Any(line => line.VoicePaths.Count != 1))
                throw new Exception("丢失虚拟挂载、物理包来源或唯一音轨锚点");
            var reopened = ProjectRepository.Open(project.Root);
            reopened.Document.SourceRoot = Path.Combine(root, "暂不可访问原盘");
            ProjectTextService.Run(reopened);
            if (Paired(reopened) != 2 || reopened.Document.PatchDistributions?.Single().DocumentHash != proof.DocumentHash)
                throw new Exception("离线重开丢失已记录的封包见证");

            var online = ProjectRepository.Open(project.Root);
            online.Document.SourceRoot = project.Document.SourceRoot;
            string original = Path.Combine(online.Document.SourceRoot, proof.Package);
            using (var file = new FileStream(original, FileMode.Append)) file.WriteByte(0x5A);
            ProjectTextService.Run(online);
            ProjectOrganizer.Run(online);
            if (Paired(online) != 0 || File.Exists(Path.Combine(online.Root, "整理结果", "汉化版文本", "逐句对照.txt")))
                throw new Exception("源指纹失效后仍沿用旧对照");
        });

        test("可读的任意虚拟 XP3 成员缺少补丁挂载证据", () =>
        {
            var project = Extract(root, "虚拟附加内容", "bonus.xp3", outer: "patch.xp3");
            if (!project.Assets.Any(asset => asset.Package == "patch.xp3") ||
                project.Document.PatchDistributions is { Count: > 0 } || Paired(project) != 0)
                throw new Exception("外层普通补丁名将附加内容误报为已验证的挂载");

            var changed = Extract(root, "挂载指纹变化", "patch.xp3", outer: "patch.xp3");
            if (Paired(changed) != 2) throw new Exception("初始虚拟补丁未读取");
            using (var file = new FileStream(Path.Combine(changed.Document.SourceRoot, "patch.xp3"), FileMode.Append)) file.WriteByte(1);
            ProjectTextService.Run(changed);
            if (Paired(changed) != 0)
                throw new Exception("虚拟挂载失效后还按外层名称确认配对");
        });
        test("KAG 重复的语音参数按实际生效的音轨核对汉化对照", () =>
        {
            var project = Extract(root, "重复音轨参数", "patch.xp3", replaceVoice: true);
            if (Paired(project) != 1 || project.Lines.Single(l => l.Original == "我们在这里。").VoiceName != "voice/clip_b.wav")
                throw new Exception("被覆盖的首个语音参数给出了虚假的逐句对照");
        });
        test("虚拟补丁内严格 GBK 的 KAG 文本能按原字节还原", () =>
        {
            const string text = "我们在这里等什么？请选〇号。";
            byte[] bytes = Encoding.GetEncoding(936).GetBytes("*opening\n[image storage=backdrop]\n" + text + "[pl]\n");
            var project = Extract(root, "虚拟补丁GBK", "patch.xp3", bytes);
            if (!project.Lines.Any(line => line.Original == text && line.SourceScript.Contains("language-support.xp3")))
                throw new Exception("可信虚拟补丁里的 GBK 记录没有按实际解码");
        });
        test("虚拟补丁 GBK 回退拒绝不同字表也可读的同一载荷及非脚本", () =>
        {
            const string ambiguous = "我们在这里等什么？";
            var codec = Encoding.GetEncoding(936);
            var zh = codec.GetBytes("*opening\n[image storage=backdrop]\n" + ambiguous + "[pl]\n");
            var alternate = Extract(root, "双字表GBK", "patch.xp3", zh);
            const string unique = "我们在这里等什么？请选〇号。";
            var noShape = Extract(root, "无语法GBK", "patch.xp3", codec.GetBytes(unique));
            var unmounted = Extract(root, "未声明GBK", "bonus.xp3", codec.GetBytes("*opening\n[image storage=backdrop]\n" + unique));
            if (new[] { alternate, noShape, unmounted }.Any(result => result.Lines.Any(line => line.SourceScript.Contains("language-support.xp3"))))
                throw new Exception("来历、字表或脚本语法未确认的文本取得 GBK 结论");
        });
    }

    private static int Paired(ProjectSession project) => project.Lines.Count(l => !l.PatchOnly && l.PatchReadings is { Count: > 0 });

    private static ProjectSession Extract(string root, string name, string member, byte[]? bytes=null, bool replaceVoice=false, string outer="language-support.xp3")
    {
        string game = Path.Combine(root, name, "游戏");
        string output = Path.Combine(root, name, "输出");
        Directory.CreateDirectory(game);
        static byte[] Text(string s) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(s)];
        static string Page(string label, string key, string text) =>
            $"*{label}\n[speaker name=花][playse storage=voice/{key}.wav]\n{text}[pl]\n";
        string original = Page("a", "clip_a", "わたしはここにいます。") + Page("b", "clip_b", "また会えましたね。") + "朝になりました。[pl]\n";
        string patch = Page("b", "clip_b", "我们又见面了。") + Page("a", "clip_a", "我们在这里。") + "现在已经天亮了。[pl]\n";
        if (replaceVoice)
            patch = patch.Replace("storage=voice/clip_a.wav]", "storage=voice/clip_a.wav storage=voice/clip_b.wav]", StringComparison.Ordinal);
        File.WriteAllBytes(Path.Combine(game, "data.xp3"), Xp3Tests.Make("scenario/story.ks", Text(original)));
        File.WriteAllBytes(Path.Combine(game, outer), Xp3VirtualBoxTests.Wrap(out _, (member, Xp3Tests.Make("story.ks", bytes??Text(patch)))));
        foreach (var key in new[] { "clip_a", "clip_b" })
        {
            byte[] samples = DemoData.Tone();
            if(key == "clip_b") samples[^2] ^= 1;
            File.WriteAllBytes(Path.Combine(game, key + ".xp3"), Xp3Tests.Make("voice/" + key + ".wav", samples));
        }

        var entrance = new GameScanner().Scan(game).Candidates.Single(c => c.EngineId == "kirikiri");
        return Task.Run(() => ProjectWorkflow.ExtractAsync(entrance, output, false)).GetAwaiter().GetResult();
    }
}
