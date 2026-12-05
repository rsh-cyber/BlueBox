using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task024ProjectTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-024 Meta upgrade tracks archive references and literal writes without changing source files", () =>
        {
            var project = MakeProject(root, "drop-upgrade", "Ren'Py");
            var image = AddAsset(project, "game/core.rpa", "private/visual.png", Picture(17), "image");
            image.ArchiveIndex = null;
            project.Document.PackageCoverage = [new() { Source="game/core.rpa", Format="RPA", DirectoryReadable=true, DirectoryEntries=2 }];
            var script = """
                init python:
                    open(config.basedir + "/notice.png", "wb").write(renpy.file("private/visual.png").read())
                    open(config.basedir + "/notes", "w").write("We left this message for the person who finds the paper door.")
                """;
            AddAsset(project, "game/core.rpa", "stage.rpy", Encoding.UTF8.GetBytes(script), "script");
            Save(project);

            ProjectOrganizer.Run(project);
            var reopened = Reopen(project.Root);
            var tagged = reopened.Assets.Single(a => a.Id == image.Id);
            Require(tagged.BrowseCategory == "Meta图像" && tagged.BrowseGroup == "脚本投放" &&
                tagged.CategoryEvidence.Contains("stage.rpy") && tagged.CategoryEvidence.Contains("notice.png"),
                "The archived source image lost its exact script and target proof.");
            var literal = reopened.Assets.Single(a => a.BrowseCategory == "Meta文档" && a.ParentResource != null);
            Require(literal.BrowseGroup == "脚本投放" && literal.CategoryEvidence.Contains("notes") &&
                File.ReadAllText(literal.RawPath) == "We left this message for the person who finds the paper door.",
                "The literal document was not reproduced verbatim.");
            Require(!File.Exists(Path.Combine(project.Document.SourceRoot, "notice.png")) &&
                !File.Exists(Path.Combine(project.Document.SourceRoot, "notes")), "The program wrote the script destination itself.");

            ProjectOrganizer.Run(reopened);
            var after = Reopen(project.Root);
            Require(after.Assets.Count == reopened.Assets.Count &&
                after.Assets.Single(a => a.Id == image.Id).CategoryEvidence == tagged.CategoryEvidence,
                "Reorganization duplicated the restored asset or changed its proof.");
        });

        test("TASK-024 compiled drops retain original line, pickle byte offset and target after reopening", () =>
        {
            var project = MakeProject(root, "compiled-drop", "Ren'Py");
            var document = AddAsset(project, "game/core.rpa", "messages/note.txt",
                Encoding.UTF8.GetBytes("Someone left a small note at the end of this long hallway."), "script");
            var code = "except: open(config.basedir + '/arrived.txt', 'wb').write(renpy.file('messages/note.txt').read())";
            var script = AddAsset(project, "game/core.rpa", "chapter.rpyc", Task024RenpyCompiledTests.Rpc2(code, 128), "script");
            Save(project);
            ProjectOrganizer.Run(project);
            var reopened = Reopen(project.Root).Assets.Single(a => a.Id == document.Id);
            var proof = reopened.MetaScriptDrops?.Single();
            Require(reopened.BrowseCategory == "Meta文档" && proof is { Line: 128, ByteOffset: > 0 } &&
                proof.ScriptSha256 == script.Sha256 && proof.Script == script.Id && proof.Target == "arrived.txt" &&
                proof.Reference == "messages/note.txt" && proof.OffsetBasis.StartsWith("RPC2"),
                "Compiled source provenance or literal write target was lost.");
        });

        test("TASK-024 compiled drop preserves canonical encoded text and rejects tokens in routine or ambiguous writes", () =>
        {
            var project = MakeProject(root, "encoded-drop", "Ren'Py");
            string encoded = Convert.ToBase64String(Enumerable.Range(0, 95).Select(i => (byte)(i * 37 + 29)).ToArray());
            string malformed = encoded[..^2] + "9=";
            var script = $"""
                except: open(config.basedir + '/sealed note', 'w').write('{encoded}')
                except: open(config.basedir + '/malformed.txt', 'w').write('{malformed}')
                except: open(config.basedir + '/cache/token.txt', 'w').write('{encoded}')
                except: open(config.basedir + '/short.txt', 'w').write('R3VhcmRDYWNoZQ==')
                """;
            AddAsset(project, "game/core.rpa", "coded.rpyc", Task024RenpyCompiledTests.Rpc2(script, 42), "script");
            Save(project);

            ProjectOrganizer.Run(project);
            var asset = Reopen(project.Root).Assets.Single(a => a.BrowseCategory == "Meta文档");
            Require(asset.MetaScriptDrops?.Single() is { Target: "sealed note", Line: 42, Reference: null } &&
                asset.CategoryEvidence.Contains("Base64", StringComparison.Ordinal) &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(Encoding.ASCII.GetBytes(encoded)),
                "Encoded text was not preserved and attributed to its exact write instruction.");
        });

        test("TASK-024 TJS mount references require verifiable source and preserve a routine savedata target", () =>
        {
            var project = MakeProject(root, "tjs-drop", "Kirikiri / XP3");
            var icon = AddAsset(project, "script.xp3", "scene/secret.png", Picture(232), "image");
            AddAsset(project, "other.xp3", "scene/secret.png", Picture(9), "image");
            AddAsset(project, "script.xp3", "scene/ordinary.png", Picture(8), "image");
            var source = """
                Storages.copyFile("script.xp3>scene/secret.png", "letter.png");
                Storages.copyFile("scene/ordinary.png", "savedata/icon.png");
                (new BinaryStream("letter.txt", BinaryStream.bsWrite)).write("Please take the letter with you when you leave the hallway.");
                """;
            AddAsset(project, "script.xp3", "launch.tjs", Encoding.UTF8.GetBytes(source), "script");
            Save(project);
            ProjectOrganizer.Run(project);
            var assets = Reopen(project.Root).Assets;
            var picture = assets.Single(a => a.BrowseCategory == "Meta图像");
            var text = assets.Single(a => a.BrowseCategory == "Meta文档");
            Require(picture.Id == icon.Id && picture.MetaScriptDrops?.Single().Target == "letter.png",
                "The exact TJS reference was omitted or the savedata image was promoted.");
            Require(text.MetaScriptDrops?.Single().TextEncoding == "utf-16le" &&
                File.ReadAllBytes(text.RawPath).SequenceEqual(Encoding.Unicode.GetBytes("Please take the letter with you when you leave the hallway.")),
                "Kirikiri UTF-16LE bytes or the supporting encoding evidence changed.");
        });

        test("TASK-024 Meta resolution rejects different hashes, routine output and invalid paths", () =>
        {
            var project = MakeProject(root, "drop-guard", "Ren'Py");
            AddAsset(project, "game/main.rpa", "dir/visual.png", Picture(1), "image");
            AddAsset(project, "game/overlay.rpa", "dir/visual.png", Picture(2), "image");
            AddAsset(project, "game/main.rpa", "other/typography.png", Picture(3), "image");
            var script = """
                init python:
                    open(config.basedir + "/ambiguous.png", "wb").write(renpy.file("dir/visual.png").read())
                    open(config.basedir + "/not-a-match.png", "wb").write(renpy.file("typography.png").read())
                    open(config.basedir + "/savedata/preview.png", "wb").write(renpy.file("other/typography.png").read())
                    open(config.basedir + "/../invalid.png", "wb").write(renpy.file("other/typography.png").read())
                    open(config.basedir + "/firstrun", "w").write("This is a routine application initialization marker.")
                    open(config.basedir + "/cache/log.txt", "w").write("This looks like a document but belongs to the cache.")
                    open(config.basedir + "/settings.json", "w").write("This looks like a document but is a configuration.")
                    open(dynamic_base + "/computed.png", "wb").write(renpy.file("other/typography.png").read())
                    shutil.copy("other/typography.png", "disk-copy.png")
                """;
            AddAsset(project, "game/main.rpa", "stage.rpy", Encoding.UTF8.GetBytes(script), "script");
            Save(project);

            ProjectOrganizer.Run(project);
            Require(Reopen(project.Root).Assets.All(a => !MetaAssets.IsCategory(a.BrowseCategory)),
                "A routine, unresolved, or ambiguous write was treated as Meta.");
        });

        test("TASK-024 Unity localized routes and same-object readings survive organization and WPF", () =>
        {
            var project = MakeProject(root, "localization-ui", "Unity");
            project.Lines = [
                Line("first", "arrival", "The east wing is open.", "东翼已开放。"),
                Line("second", "departure", "The west wing is shut.", "西翼已关闭。")
            ];
            ScenarioText.Save(project, project.Lines);
            Save(project);
            ProjectOrganizer.Run(project);
            string translated = Path.Combine(project.Root, "整理结果", "翻译文本", "逐句对照.txt");
            Require(File.Exists(translated) && File.ReadAllText(translated).Contains("东翼已开放。") &&
                File.ReadAllText(translated).Contains("zh-cn"), "The exact same-object locale pair was lost in export.");

            var window = new MainWindow(true, Path.Combine(project.Root, "fixture-settings.json"));
            try
            {
                window.DisplaySession(project);
                var patch = Control<Button>(window, "PatchFilterButton");
                Require((string)patch.Content == "翻译文本" && patch.Visibility == Visibility.Visible, "Translation view missing.");
                patch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var route = Control<ComboBox>(window, "RoutePicker");
                Require(route.Visibility == Visibility.Visible && route.Items.Contains("departure"), "Native section was not indexed as a route.");
                route.SelectedItem = "arrival";
                var list = Control<ListBox>(window, "StoryList");
                Require(list.Items.Count == 1 && ((DialogueLine)list.Items[0]).Id == "first", "Exact route selection did not filter.");
                list.SelectedIndex = 0;
                Require(window.FindName("OriginalTextPreview") is TextBox { Visibility: Visibility.Visible } original &&
                    original.Text.Contains("The east wing is open.") && original.Text.Contains("原文 [英语]") &&
                    Control<TextBox>(window, "TextPreview").Text.Contains("译文 [简体中文]") &&
                    Control<TextBox>(window, "TextPreview").Text.Contains("东翼已开放。"), "Parallel bilingual preview missing.");
                var persisted = Reopen(project.Root).Lines.Single(line => line.Id == "first");
                Require(persisted.OriginalLanguage == "en-us" && persisted.PatchReadings is [{ Language: "zh-cn" }],
                    "Showing the friendly language labels changed the persisted locale IDs.");
                Control<Button>(window, "StoryFilterButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(Control<TextBox>(window, "OriginalTextPreview").Visibility == Visibility.Collapsed,
                    "Returning to original text did not restore the single pane.");
            }
            finally { window.Close(); }
        });
    }

    private static DialogueLine Line(string id, string label, string original, string translation)
    {
        // Deserialize like a reopened project, using the persisted locale fields.
        string json = JsonSerializer.Serialize(new
        {
            id, nativeSection = label, original, sourceScript = "tables/localized.txt", originalLanguage = "en-us",
            patchReadings = new[] { new { text = translation, speaker = "", script = "tables/localized.txt",
                location = label + " / row 1", line = 1, evidence = "Unity · 键控精确对齐", language = "zh-cn" } }
        }, DataJson.LineOptions);
        return JsonSerializer.Deserialize<DialogueLine>(json, DataJson.LineOptions)!;
    }

    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);

    internal static ProjectSession MakeProject(string root, string name, string engine)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "task024-project", name)).FullName;
        string source = Directory.CreateDirectory(Path.Combine(root, "task024-source", name)).FullName;
        return new() { Root = folder, Document = new() { SourceRoot = source, Title = name, Engine = engine, MetaRevision = 1 } };
    }

    internal static AssetRecord AddAsset(ProjectSession project, string package, string name, byte[] bytes, string kind)
    {
        string id = package.Replace('\\', '/') + "/" + name;
        string path = SafeFiles.Child(Path.Combine(project.Root, "资源"), id);
        string hash = SafeFiles.WriteNew(path, bytes);
        var result = new AssetRecord
        {
            Id = id, Package = package, OriginalName = name, Name = name, ArchiveIndex = project.Assets.Count,
            RawPath = path, Sha256 = hash, StoredSize = bytes.Length, DecodedSize = bytes.Length,
            Kind = kind, Category = kind == "image" ? "其他图像" : "脚本与文案", PreviewPath = kind == "image" ? path : ""
        };
        project.Assets.Add(result);
        return result;
    }

    internal static void Save(ProjectSession project)
    {
        DataJson.Save(project.ProjectFile, project.Document);
        ProjectRepository.WriteAssetIndex(project);
    }

    internal static ProjectSession Reopen(string root)
    {
        var project = ProjectRepository.Open(root);
        ResourceGroups.Apply(project);
        return project;
    }

    internal static byte[] Picture(byte value) => PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [value, 2, 3, 255] });

    internal static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
