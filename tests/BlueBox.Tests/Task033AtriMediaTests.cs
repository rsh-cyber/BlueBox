using System.IO;
using System.IO.Compression;
using System.Text.Json;
using BlueBox.Core;

internal static class Task033AtriMediaTests
{
    // Independent PSB v3 writer with language slots, a stamp, a metadata-only row and malformed metadata.
    private const string MultilingualScene =
        "eNrtnc1P1EAYxqfbdvmG+jFnywFNFImAejQREz1pTJAzKbuzSxVa0nb1DOjBeDAmJurFxOjJqxeNMZ79Dzy7oIkXPWCMN9/ZHdySuCzWDdDt80ueTelMZ8oz806bpby9Oj3FdMbYqNLcbcZekx7fYewp6YWSxFq26ENjYL+hDZCGmpcv69uU" +
        "yeO71XYvvEzd2CMggYxdzAPQaq3IwYOOjX+MLUiyJujwAIDUxa3RojwPjzr+mm/AA6Di3YQHoMk6gbkBANYB3BN27vW/Cx6ABGsC5g0A6Y/jbngA2nQv0QMPMrV2YLyzG+t45guA7MR7HzzIxDUd45yNeO6HB4DiHfMAgOzE+wA8AG26hxiE" +
        "B6mLf4wZAOBf1owheAC2uQ+w4AFoTT0TBHwAYP8QwQJArMEC0IISsoV0LN8wtiDJmpAgg8gGso4AsKcs/mc5SD+fkMUHKArICgKa8LnNc2MRmSUASB1fcb/QsfjI8gGS3BskmDcRskcAsK+owALQJkrIKpIpfmG8s3vdSJAFZAOZQwBIJbdg" +
        "QSb4jgw/meA6Mn4AYm0X50EJWScA2FMELABtYg5ZRVLHjz0cszlkoQAgdZRgAdgGf4eZQn4io0imseTzP5Z8h7B8x5x8l4zMJy5zUcr8VDKfiHWYqVwRptqwSSOkUdJZ0iXSZdIMaVbOPVb/bvoe6QHpCek56SXpHekjKRJhxK44QeBEfmCf" +
        "ZxfdIIzsouss+OWKGGOBcIosFE5QmGfTS8K5IQJ7ik2Lgu8V7QXHK1ecsqo2oepN/Kl4gV2bd4N4vQXXE7OnxtmMd9N3C6Joe7WuXd+rtzGp2phkI+74UScMRcQqXiUURVZdeVNdeV9dfVVdffTl4dv11fvUSlhZWvKDiBpaFJFTdCLHnhcB" +
        "dVRv5nTdMKv+OWxpmxY2tuzG5rClbxbJ/8ar/aBvFso9x0icjjDjO+WD4PKBL/kHX1Mzc6ZuGqYZq/SBdIYafUZa12SP+fjxsocy6a4aKa5pdqPbI6RztdM0/tYp13iO69xoVmzyPO/i3baVixfzHt675feubRpbfOF9pjZcP8xUrTUakbXk" +
        "aebjO2TpCTUdx1SFmM1GvK6uprHG+/kAH9R2p68hbvEDifrSY6ZqRJI2jqtzPrmD8zVq53tQ44dad/UbMq+WNw==";

    // A 25 ms Ogg Opus track encoded from generated silence.
    private const string Track = "T2dnUwACAAAAAAAAAAAAAAAAAAAAAAIotXIBE09wdXNIZWFkAQE4AYC7AAAAAABPZ2dTAAAAAAAAAAAAAAAAAAABAAAASZW+VAEuT3B1c1RhZ3MGAAAAZmZtcGVnAQAAABQAAABlbmNvZGVyPUxhdmMgbGlib3B1c09nZ1MABOgFAAAAAAAAAAAAAAIAAABgZe3FAg8ReAvkwTbsxY2MSUaZpCaweAfJcifhROpV8fDA1d3pUmA=";

    internal static void Run(string root, Action<string,Action> test)
    {
        test("TASK-033 PSB v3 多语言四字段恢复文案、说话人及 Opus 引用", () =>
        {
            var project = Project(Path.Combine(root, "task033-psb-slots"));
            var audio = Add(project, "voice.xp3", "line_01.opus", "audio", Convert.FromBase64String(Track));
            project.Document.IndexedVoiceNames.Add(audio.Id);

            var report = ProjectTextService.Run(project, enableSemantic: false);
            var script = JsonSerializer.SerializeToElement(report.Scripts.Single());
            if (report.FailedScripts != 0 || project.Lines.Count != 2 || script.GetProperty("VisualEvents").GetInt32() != 1 ||
                script.GetProperty("unsupportedRows").GetInt32() != 1)
                throw new Exception("四字段正文、已知图片事件或损坏记录的分类有误。");

            var dialogue = project.Lines[0];
            var narration = project.Lines[1];
            if (dialogue.Original != "First dialogue." || dialogue.Speaker != "Narrator A" ||
                dialogue.ScriptVariants is not { Count: 2 } variants ||
                variants[0] != new ScriptTextVariant(1, "Speaker B", "Second language.") ||
                variants[1] != new ScriptTextVariant(2, "Speaker C", "Third language.") ||
                narration.Original != "Unvoiced narration." || narration.Speaker.Length != 0)
                throw new Exception("原语言、其他语言或说话人和旁白字段读取有误。");
            if (!dialogue.IndexedVoiceEntries.SequenceEqual([audio.Id]) || !dialogue.VoicePaths.SequenceEqual([audio.RawPath]) ||
                dialogue.VoiceCall?.Reference != "line_01" || narration.VoicePaths.Count != 0)
                throw new Exception("四字段台词未关联唯一的原始 Opus 资源。");
            using var track = ProjectRepository.OpenAudioForPreview(project, dialogue, audio.RawPath);
            if (KirikiriMedia.Identify(track) != ".opus")
                throw new Exception("关联音轨未通过 Opus 试听原件校验。");
        });
        test("TASK-033 旧版已读取但没有台词的 PSB 项目可重新解析", () =>
        {
            var project = Project(Path.Combine(root, "task033-psb-upgrade"));
            project.Document.OrganizerRevision = ProjectOrganizer.Revision;
            project.Document.KagTextRevision = 7;
            if (!ProjectTextService.NeedsVoiceUpgrade(project))
                throw new Exception("旧版成功读取的场景没有导出台词时未提示重解析。");
            ProjectTextService.Run(project, enableSemantic: false);
            if (project.Lines.Count != 2 || project.Document.KagTextRevision != ProjectTextService.KagRevision)
                throw new Exception("重解析未恢复旧版漏掉的台词或未记入当前剧本版本。");
        });
    }

    private static ProjectSession Project(string root)
    {
        var project = new ProjectSession { Root = root, Document = new() { Engine = "Kirikiri / XP3" } };
        Add(project, "script.xp3", "chapter.scn", "script", SceneFixture());
        return project;
    }

    internal static byte[] SceneFixture()
    {
        using var input = new MemoryStream(Convert.FromBase64String(MultilingualScene));
        using var zip = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zip.CopyTo(output);
        return output.ToArray();
    }

    private static AssetRecord Add(ProjectSession project, string package, string name, string kind, byte[] bytes)
    {
        string id = package + "/" + name;
        string path = SafeFiles.Child(project.Root, id);
        var asset = new AssetRecord
        {
            Id = id, Name = name, Package = package, RawPath = path, Kind = kind, DecodedSize = bytes.Length,
            Sha256 = SafeFiles.WriteNew(path, bytes)
        };
        project.Assets.Add(asset);
        return asset;
    }
}
