using System.IO;
using BlueBox.Core;

internal static class Task040BatchPlanningTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-040 自由槽位按输入顺序展开三组笛卡尔积", () =>
        {
            var slots = BatchPortraitComposer.BuildFreeSlots([
                new("body", [Option("b1"), Option("b2")]),
                new("outfit", [Option("o1"), Option("o2")]),
                new("face", [Option("f1"), Option("f2")])
            ]);

            var plan = BatchPortraitComposer.PlanJobs("hero", slots);

            Require(!plan.ExceedsLimit && plan.TotalCombinations == 8 && plan.Jobs.Count == 8,
                "2 × 2 × 2 应生成八张图。");
            Require(plan.Jobs.Select(job => string.Join("/", job.Layers.Select(layer => layer.Key))).SequenceEqual([
                "b1/o1/f1", "b1/o1/f2", "b1/o2/f1", "b1/o2/f2",
                "b2/o1/f1", "b2/o1/f2", "b2/o2/f1", "b2/o2/f2"
            ]), "选项顺序与组合内图层顺序应保持一致。");
            Require(plan.Jobs[0].FileName == "hero_b1_o1_f1.png", "文件名应体现按顺序选用的选项。");
        });

        test("TASK-040 可选项保留有图层的组合并在限额比较前排除空图", () =>
        {
            BatchPortraitSlot[] slots = [new("body", [Option("body")], true), new("face", [Option("face")], true)];
            var plan = BatchPortraitComposer.PlanJobs("hero", slots, maxCombinations: 3);

            Require(plan is { TotalCombinations: 3, ExceedsLimit: false, Jobs.Count: 3 },
                "2 × 2 应减去全部选无的空图，三张图刚好达到限额。");
            Require(plan.Jobs.Select(job => job.FileName).SequenceEqual([
                "hero_body_face.png", "hero_body.png", "hero_face.png"
            ]), "无图层的选项应排在显式选项之后。");

            var emptyOption = BatchPortraitComposer.PlanJobs("hero", [new("face", [new("empty", []), Option("face")], true)]);
            Require(emptyOption is { TotalCombinations: 1, Jobs.Count: 1 } && emptyOption.Jobs[0].FileName == "hero_face.png",
                "显式空选项与隐式留空都不可单独生成空图。");
            Require(BatchPortraitComposer.PlanJobs("hero", [new("required", [])]).TotalCombinations == 0,
                "必选槽位没有候选时无法组成图像。");
        });

        test("TASK-040 固定图层去重并让全部选无仍可导出固定图层", () =>
        {
            var selected = Layer("selected") with { LayerId = "101" };
            var sameId = Layer("same-id") with { LayerId = "101" };
            var sameGeometry = selected with { Key = "same-geometry", LayerId = "202" };
            var differentOffset = sameGeometry with { Key = "other-offset", Left = 3 };
            var differentOpacity = selected with { Key = "other-opacity", LayerId = null, Opacity = 160 };
            var slots = new BatchPortraitSlot[] { new("pick", [new("selected", [selected])], AllowNone: true) };

            var plan = BatchPortraitComposer.PlanJobs("hero", slots, [sameId, sameGeometry, differentOffset, differentOpacity]);

            Require(plan is { TotalCombinations: 2, Jobs.Count: 2 }, "固定图层应让隐式留空选择也生成图像。");
            Require(plan.Jobs[0].Layers.Select(layer => layer.Key).SequenceEqual(["selected", "other-offset", "other-opacity"]),
                "同 ID 或同路径及参数的固定图层要去重，保留不同偏移或透明度。");
            Require(plan.Jobs[1].Layers.Select(layer => layer.Key).SequenceEqual([
                "same-id", "same-geometry", "other-opacity"
            ]), "全选无时应按输入顺序合并固定图层。");
        });

        test("TASK-040 组合计数溢出饱和并在默认和硬限额上提前返回", () =>
        {
            BatchPortraitSlot[] many = Enumerable.Repeat(new BatchPortraitSlot("optional", [Option("layer")], true), 63).ToArray();
            var exactlyMax = BatchPortraitComposer.PlanJobs("hero", many);
            var overflow = BatchPortraitComposer.PlanJobs("hero", [.. many, many[0]]);
            var zero = BatchPortraitComposer.PlanJobs("hero", [.. many, many[0], new("required", [])]);
            Require(exactlyMax is { TotalCombinations: long.MaxValue, ExceedsLimit: true, Jobs.Count: 0 } &&
                overflow is { TotalCombinations: long.MaxValue, ExceedsLimit: true, Jobs.Count: 0 } &&
                zero is { TotalCombinations: 0, ExceedsLimit: false, Jobs.Count: 0 },
                "应安全计数 2^63−1 并在更大值上饱和，末尾空必选槽位仍应使乘积归零。");

            var defaultCap = BatchPortraitComposer.PlanJobs("hero", [new("many", RepeatedOptions(501))]);
            var hardCap = BatchPortraitComposer.PlanJobs("hero", [new("many", RepeatedOptions(2001))], maxCombinations: int.MaxValue);
            Require(defaultCap is { TotalCombinations: 501, MaxCombinations: 500, ExceedsLimit: true, Jobs.Count: 0 } &&
                hardCap is { TotalCombinations: 2001, MaxCombinations: 2000, ExceedsLimit: true, Jobs.Count: 0 },
                "默认最多 500 个组合，自定义上限最多 2000。");
        });

        test("TASK-040 批量文件名按选项别名清理并避免名称及后缀碰撞", () =>
        {
            var stack = new[] { Layer("a") };
            var named = BatchPortraitComposer.PlanJobs("hero", [new("names", [
                new("a", stack, "pose/1"), new("b", stack, "POSE/1"), new("c", stack, "pose_1_2"),
                new("d", stack, "pose/1"), new("e", stack, "pose\\2:1")
            ])]);
            Require(named.Jobs.Select(job => job.FileName).SequenceEqual([
                "hero_pose_1.png", "hero_POSE_1_2.png", "hero_pose_1_2_2.png", "hero_pose_1_3.png", "hero_pose_2_1.png"
            ]), "重名匹配应忽略大小写，遇到其他选项占用的后缀须继续顺延。");

            var reserved = BatchPortraitComposer.PlanJobs("CON", [new("reserved", [new("", stack), new("", stack)])]);
            Require(reserved.Jobs.Select(job => job.FileName).SequenceEqual(["_CON.png", "_CON_2.png"]),
                "空选项名不可使批量输出文件使用 Windows 保留名称。");
        });

        test("TASK-040 预设按服装与表情的配对补齐图层并维持 PSD 层序", () =>
        {
            var eyes = StandLayer("eyes", "目", 50);
            var normalLegs = StandLayer("legs", "足", 10);
            var otherLegs = StandLayer("legs-alt", "足", 10, visible: false);
            var shirt = StandLayer("shirt", "体", 20);
            var sweater = StandLayer("sweater", "体", 20);
            KirikiriStandPreset[] dresses = [new("shirt", "衬衫", ["shirt", "legs-alt"]), new("sweater", "毛衣", ["sweater"])];
            KirikiriStandPreset[] faces = [
                new("smile", "笑", ["eyes"]), new("blank", "无", []) { EmptyAliases = ["足なし"] }
            ];
            var set = new KirikiriStandSet("hero", "hero.pbd", KirikiriStandEncoding.Auto,
                [eyes, shirt, normalLegs, otherLegs, sweater], [], StandInfo: new(dresses, faces, ["足"]));

            var slots = BatchPortraitComposer.BuildPresetSlots(set, dresses, faces);
            var plan = BatchPortraitComposer.PlanJobs(set.CharacterName, slots);

            Require(plan is { TotalCombinations: 4, Jobs.Count: 4 }, "服装与表情应生成完整 2 × 2 配对。");
            Require(plan.Jobs.Select(job => string.Join("/", job.Layers.Select(layer => layer.LayerId))).SequenceEqual([
                "legs-alt/shirt/eyes", "legs-alt/shirt", "legs/sweater/eyes", "sweater"
            ]), "显式选中的腿部及空别名应阻止回填，只在允许的组合中加入默认腿并按底到顶排列。");
        });

        test("TASK-040 预设允许单边选择且计入只有回填图层的组合", () =>
        {
            var legs = StandLayer("legs", "足", 10);
            KirikiriStandPreset[] faces = [
                new("default", "默认", []), new("blank", "无", []) { EmptyAliases = ["足なし"] }
            ];
            var set = new KirikiriStandSet("hero", "hero.pbd", KirikiriStandEncoding.Auto,
                [legs], [], StandInfo: new([], faces, ["足"]));

            var slots = BatchPortraitComposer.BuildPresetSlots(set, [], faces);
            var plan = BatchPortraitComposer.PlanJobs(set.CharacterName, slots, maxCombinations: 1);

            Require(plan is { TotalCombinations: 1, ExceedsLimit: false, Jobs.Count: 1 } &&
                plan.Jobs[0].Layers.Single().LayerId == "legs", "空图应排除，只有默认腿的表情应计入限额并可导出。");
            Require(BatchPortraitComposer.PlanJobs("hero", BatchPortraitComposer.BuildPresetSlots(set, [], [])).Jobs.Count == 0,
                "批量预设需要至少选择一项服装或表情。");
        });

        test("TASK-040 任意结构坐标表分组组合按 PSD 层序绘制", () =>
        {
            var top = StandLayer("top", "face", 20) with { Left = 4, Top = -6, Opacity = 200 };
            var missing = StandLayer("missing", "face", 22) with { ImagePath = null };
            var high = StandLayer("high", "body", 14);
            var low = StandLayer("low", "body", 5);
            var set = new KirikiriStandSet("hero", "hero.txt", KirikiriStandEncoding.Auto,
                [high, top, missing, low], [new("face", "face"), new("body", "body")]);

            var slots = BatchPortraitComposer.BuildGroupSlots(set, [new("face", [missing, top], true), new("body", [high, low])]);
            var plan = BatchPortraitComposer.PlanJobs(set.CharacterName, slots);

            Require(plan is { TotalCombinations: 4, Jobs.Count: 4 }, "找不到文件的图层不可成为分组选项。");
            Require(plan.Jobs.Select(job => string.Join("/", job.Layers.Select(layer => layer.LayerId))).SequenceEqual([
                "high/top", "low/top", "high", "low"
            ]), "组选择顺序不能改变组合内的 PSD 绘制顺序。");
            Require(plan.Jobs[0].Layers[1] is { Left: 4, Top: -6, Opacity: 200 }, "分组应保留表中偏移及不透明度。");
        });

        PortraitStackLayer Layer(string key) => new(key, key, Path.Combine(root, key + ".png"), 0, 0);
        BatchPortraitOption Option(string key) => new(key, [Layer(key)]);
        BatchPortraitOption[] RepeatedOptions(int count) => Enumerable.Repeat(Option("layer"), count).ToArray();
        KirikiriStandLayer StandLayer(string key, string group, int z, bool visible = true) =>
            new(key, key, group, group, 0, 0, 10, 10, 255, visible, Layer(key).ImagePath, null, z);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
