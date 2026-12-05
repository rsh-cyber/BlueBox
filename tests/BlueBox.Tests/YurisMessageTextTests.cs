using BlueBox.Core;

internal static class YurisMessageTextTests
{
    internal static void Run(Action<string, Action> test)
    {
        var japanese = Rules(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["川辺"] = "川辺",
            ["旧名"] = "遥",
            ["？？？／遥"] = "？？？",
        });
        var localized = Rules(new Dictionary<string, string>(StringComparer.Ordinal) { ["河边"] = "河边" });

        test("YU-RIS 只按经证明的行首登记名拆分并保留原始正文", () =>
        {
            Expect("川辺「切符は『青』です」\n", japanese, "dialogue", "川辺", "「切符は『青』です」\n");
            Expect("旧名『おはよう』", japanese, "dialogue", "遥", "『おはよう』");
            Expect("？？？／遥（おやすみ）", japanese, "dialogue", "？？？", "（おやすみ）");
            Expect("河边「请稍等。」", localized, "dialogue", "河边", "「请稍等。」");
            Expect("河边「请稍等。」", japanese, "script-text");
        });

        test("YU-RIS 保留旁白中的引号并对异常姓名窗前缀保持待解析", () =>
        {
            Expect("戸が開いた。", japanese, "narration");
            Expect("彼は「来た」と言った。", japanese, "narration");
            Expect("あとで川辺「来た」と書いた。", japanese, "narration");
            Expect("「こんにちは」", japanese, "narration");
            Expect("一枚目に「朝」、二枚目に『夜』とあった。", japanese, "narration");
            Expect("地図の注意書きは次の通りだった。「通行止め」", japanese, "narration");
            Expect("川辺「こんばんは", japanese, "script-text");
            Expect("川辺「こんばんは』", japanese, "script-text");
            Expect("川辺「」", japanese, "script-text");
            Expect("川辺「来た」と書いた。", japanese, "script-text");
            Expect("未登録（おはよう）", japanese, "script-text");
            Expect("一枚目に「朝」、二枚目に『夜", japanese, "script-text");
            Expect(" 川辺「こんにちは」", japanese, "script-text");
            Expect("川辺［こんばんは］", japanese, "script-text");
            Expect("川辺「きっぷです」", null, "script-text");
            Expect("戸が開いた。", null, "script-text");
        });
    }

    private static YurisScenario.MessageTextRules Rules(IReadOnlyDictionary<string, string> roles) =>
        new(roles, new Dictionary<char, char> { ['「'] = '」', ['『'] = '』', ['（'] = '）' }, [], "样本契约");

    private static void Expect(string input, YurisScenario.MessageTextRules? rules, string kind, string speaker = "", string? body = null)
    {
        var line = YurisScenario.ClassifyMessageText(input, rules);
        if (line.Kind != kind || line.Speaker != speaker || line.Text != (body ?? input))
            throw new Exception($"姓名窗处理结果不符，预期 {kind} / {speaker}，实际 {line.Kind} / {line.Speaker}。");
    }
}
