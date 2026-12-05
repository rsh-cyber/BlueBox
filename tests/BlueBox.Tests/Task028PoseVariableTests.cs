using System.IO;
using BlueBox.Core;

internal static class Task028PoseVariableTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("E-mote 默认选择器按序列选中第一项并关闭其余选项", () =>
        {
            var metadata = Metadata([Transition("alpha"), Transition("zulu"), Transition("unused")],
                [Selector("part", Option("zulu", -0.5, 0.5), Option("alpha", -2, 1))]);
            var variables = PsbPoseVariables.Read(metadata);
            Equal(variables, "part", 0);
            Equal(variables, "zulu", -0.5);
            Equal(variables, "alpha", 1);
            if (variables.TryGetValue("unused", out _)) throw new Exception("没有选择器写入的变量被标记为已选中。");
        });
        test("E-mote 缺少过渡目标的选择器项保留其序号", () =>
        {
            var disabled = Transition("invalid");
            disabled["enabled"] = false;
            var metadata = Metadata([disabled, Transition("present")],
                [Selector("part", Option("invalid", 0, 1), Option("present", 0, 1))]);
            var variables = PsbPoseVariables.Read(metadata);
            if (variables.TryGetValue("invalid", out _)) throw new Exception("禁用的过渡仍接受了选择器写入。");
            Equal(variables, "present", 1);
        });
        test("E-mote 禁用选择器不写入任何姿态变量", () =>
        {
            var selector = Selector("part", Option("alpha", 0, 1), Option("zulu", 0, 1));
            selector["enabled"] = 0;
            selector["runtimeSettings"] = true;
            var metadata = Metadata([Transition("alpha"), Transition("zulu")], [selector]);
            var variables = PsbPoseVariables.Read(metadata);
            if (variables.TryGetValue("alpha", out _) || variables.TryGetValue("zulu", out _))
                throw new Exception("禁用的选择器产生了初始写入。");
        });
        test("E-mote 相互冲突的选择器写入明确回退", () =>
        {
            var metadata = Metadata([Transition("alpha"), Transition("zulu")],
                [Selector("part", Option("alpha", 0, 1)), Selector("another", Option("zulu", 0, 1), Option("alpha", 0, 1))]);
            Reject(() => PsbPoseVariables.Read(metadata));
        });
        test("E-mote 无法验证的活动选择器字段与变量值明确回退", () =>
        {
            var selector = Selector("part", Option("alpha", 0, 1));
            selector["runtimeSettings"] = true;
            Reject(() => PsbPoseVariables.Read(Metadata([Transition("alpha")], [selector])));
            Reject(() => PsbPoseVariables.Read(Metadata([Transition("alpha")], [Selector("part", Option("alpha", 0, double.PositiveInfinity))])));
            Reject(() => PsbPoseVariables.Read(Metadata([Transition("alpha")], [Selector("part", Option("alpha", 0, 1), Option("alpha", 0, 1))])));
        });
        test("E-mote 变量标签帧与未启动时间线不覆盖中立姿态", () =>
        {
            var metadata = Map(("variableList", new object?[] { Map(("label", "head"), ("frameList", new object?[] { Map(("frame", -30)) })) }),
                ("timelineControl", new object?[] { Map(("label", "scene"), ("variableList", new object?[] { Map(("label", "head"), ("value", 30)) })) }));
            var variables = PsbPoseVariables.Read(metadata);
            if (variables.TryGetValue("head", out _)) throw new Exception("变量标签或未启动动作被误当作初始写入。");
        });
    }

    private static Dictionary<string, object?> Metadata(object?[] transitions, object?[] selectors) =>
        Map(("transitionControl", transitions), ("selectorControl", selectors));

    private static Dictionary<string, object?> Transition(string name) => Map(("label", name), ("enabled", 1));

    private static Dictionary<string, object?> Selector(string name, params object?[] options) =>
        Map(("label", name), ("enabled", 1), ("optionList", options));

    private static Dictionary<string, object?> Option(string name, double on, double off) =>
        Map(("label", name), ("onValue", on), ("offValue", off));

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    private static void Equal(PsbPoseVariables variables, string key, double want)
    {
        if (!variables.TryGetValue(key, out double actual) || actual != want)
            throw new Exception($"变量 {key} 预期为 {want}，得到 {actual}。");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("无法验证的活动选择器被接受。");
    }
}
