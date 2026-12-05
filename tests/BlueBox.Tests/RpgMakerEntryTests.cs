using System.IO;
using BlueBox.Core;

internal static class RpgMakerEntryTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("RPG Maker 独立 www/data 的有效数据库可从安装根扫描并收齐外置来源", () =>
        {
            string game = Path.Combine(root, "RPG Maker JSON 入口");
            string data = Path.Combine(game, "www", "data");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "System.json"), """
                {"gameTitle":"Harbor","startMapId":1,"partyMembers":[1],
                 "title1Name":"","title2Name":"","titleBgm":{"name":"","volume":90,"pitch":100,"pan":0}}
                """);
            File.WriteAllText(Path.Combine(data, "MapInfos.json"), """
                [null,{"id":1,"name":"Harbor","parentId":0,"order":1}]
                """);
            File.WriteAllText(Path.Combine(data, "Map001.json"), """
                {"width":1,"height":1,"data":[0,0,0,0,0,0],"events":[null]}
                """);
            File.WriteAllText(Path.Combine(data, "unrelated.json"), """{"startMapId":1}""");
            var scan = new GameScanner().Scan(game);
            var candidate = scan.Candidates.FirstOrDefault(row => row.EngineId == "rgss" && row.CanExtract);
            Require(candidate != null && ScanInventory.Same(candidate.Root, game), "没有在所选安装根匹配 RPG Maker 数据入口。");
            var project = new ExtractionService().Extract(candidate!, Path.Combine(root, "RPG Maker JSON 入口结果"));
            var loose = project.Assets.Where(asset => asset.IsLooseScenario).Select(asset => asset.Name).Order().ToArray();
            Require(loose.SequenceEqual(new[] { "www/data/Map001.json", "www/data/MapInfos.json", "www/data/System.json" }),
                "外置数据库识别范围不符。");
        });

        test("RPG Maker 扫描拒绝只有标准文件名但缺少数据库形状的目录", () =>
        {
            string game = Path.Combine(root, "RPG Maker 同名配置反例");
            string data = Path.Combine(game, "data");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "System.json"), """{"gameTitle":"Sample","startMapId":1}""");
            File.WriteAllText(Path.Combine(data, "MapInfos.json"), """[null,{"id":1,"name":"Unrelated"}]""");
            File.WriteAllText(Path.Combine(data, "Map001.json"), """{"events":[]}""");
            Require(new GameScanner().Scan(game).Candidates.All(row => row.EngineId != "rgss"),
                "同名 JSON 被当作可核验的 RPG Maker 目录。");
        });
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
