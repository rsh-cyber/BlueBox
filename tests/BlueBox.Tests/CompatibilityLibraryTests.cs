using System.IO;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class CompatibilityLibraryTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("A6 同名不同发行版保留不同结论和来源", () =>
        {
            var all = CompatibilityLibrary.Search("天使纷扰");
            var jp = CompatibilityLibrary.Search("天使☆騒々 1.11").Single();
            var krkr = CompatibilityLibrary.Search("天使☆騒々 krkr").Single();
            if (all.Count != 3 || all[0].Scope != "tested-sample" || all[0].SampleManifestSha256?.Length != 64 ||
                jp.Scope != "historical" || !jp.Finding.Contains("未通过") || !krkr.Finding.Contains("3,634") ||
                jp.Source == krkr.Source || CompatibilityLibrary.Search("天使☆騒々 unknown-edition").Count != 0)
                throw new InvalidDataException("混用了不同版本的证据。");
        });
        test("TASK-113 current sample evidence precedes historical title reports but never identifies an edition by vendor", () =>
        {
            foreach (string term in new[] { "天使☆騒々", "RIDDLE JOKER", "魔女", "柚子社" })
            {
                var items = CompatibilityLibrary.Search(term, 100);
                if (items[0] is not { Scope: "tested-sample", TestedOn: "2026-12-17", SampleManifestSha256.Length: 64 } ||
                    !items.Any(i => i.Scope == "historical") || items.Any(i => i.Match != "manual-search"))
                    throw new InvalidDataException("检索顺序、适用范围或独立历史记录缺失。");
            }
            var sample = CompatibilityLibrary.Search("RIDDLE JOKER")[0];
            var matched = KirikiriEditionInventory.Leads("renamed", [], sample.SampleManifestSha256);
            if (matched.Length != 1 || matched[0].Match != "manifest-match" ||
                KirikiriEditionInventory.Leads("柚子社", [], null).Length != 0 ||
                KirikiriEditionInventory.Leads("evimage.xp3", [], null).Length != 0 ||
                KirikiriEditionInventory.Leads("RIDDLE_JOKER", [], "different").Any(x => x.Match != "title-lead"))
                throw new InvalidDataException("自动线索未按静态清单与标题分级。");
        });
        test("A6 用户、资料线索和外部报告独立标注，引用内置工具有效", () =>
        {
            foreach (string term in new[] { "BISHOP", "对魔忍", "Softpal", "GalPhotoAuto", "HSPY", "魔女的夜宴" })
            {
                var rows = CompatibilityLibrary.Search(term);
                if (rows.Count == 0 || rows.Any(e => e.Evidence == "蓝匣已验证" || e.Limitation.Length == 0 ||
                    e.Source.Length == 0 || e.ToolIds.Any(id => !OfficialTools.Reserved(id))))
                    throw new InvalidDataException("资料来源或验证边界错误 " + term);
            }
            if (CompatibilityLibrary.Search("对魔忍", 1).Count != 1) throw new InvalidDataException("分页上限");
        });
    }
}
