using System.Text;
using BlueBox.Core;

internal static class Task024DropSyntaxTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-024 Ren'Py 静态落盘 · 归档引用、项目根锚点和证据位置", () =>
        {
            const string source = """
                label example:
                    $ open("hello.txt", "w").write("A note from the old station.")
                    python:
                        try: renpy.file("../picture.png")
                        except: open(config.basedir + "/picture.png", "wb").write(renpy.file("hidden/picture.png").read())
                        shutil.copy(os.path.join(renpy.config.basedir, "data", "record.txt"),
                                    os.path.join(config.basedir, "outside", "record.txt"))
                """;
            var drops = Find(source, ".rpy");
            Check(drops.Count == 3, "Expected three complete writes.");
            Check(drops[0].Target == "hello.txt" && Text(drops[0]) == "A note from the old station.", "Literal write was lost.");
            Check(drops[1].Target == "picture.png" && drops[1].SourcePath == "hidden/picture.png" && drops[1].Literal == null &&
                !drops[1].PhysicalSource,
                "The archived source or game-relative target was lost.");
            Check(drops[1].Line == 5 && drops[1].Offset == source.IndexOf("open(config", StringComparison.Ordinal),
                "The call originally starts on line five.");
            Check(drops[2].Target == "outside/record.txt" && drops[2].SourcePath == "data/record.txt" &&
                drops[2].PhysicalSource,
                "The fixed path components were not joined.");
        });
        test("TASK-024 Ren'Py 静态落盘 · 字节、原始字符串和多行文本", () =>
        {
            const string source = """"
                open("legacy.bin", "wb").write("\x89P\xff\377\x00")
                open("image.bin", "wb").write(b"\x89P\xff\377\x00")
                open("memo.txt", "w").write(u"""
                下一行\n\u661f
                """)
                open("path.txt", "w").write(r"\n stays literal")
                """";
            var drops = Find(source, "rpyc");
            Check(drops.Count == 4, "The lexer should preserve four different literal writes.");
            byte[] expected = [0x89, 0x50, 0xff, 0xff, 0x00];
            Check(drops.Take(2).All(drop => drop.Literal?.SequenceEqual(expected) == true), "Escaped binary bytes changed.");
            Check(Text(drops[2]).Contains("下一行\n星", StringComparison.Ordinal), "Triple-quoted Unicode was lost.");
            Check(Text(drops[3]) == @"\n stays literal", "A raw string was incorrectly interpreted.");
        });
        test("TASK-024 Python 静态落盘 · 文件句柄绑定与单次完整写入", () =>
        {
            const string source = """
                with open("outer.txt", "w") as report:
                    report.write("The first static message.")
                report.write("A reference outside the context.");
                stream = open("second.bin", "wb")
                stream.write(open("internal.bin", "rb").read())
                stream.close()
                same = open("inline.txt", "w"); same.write("One line with two statements."); same.close()
                with open("suite.txt", "w") as handle: handle.write("One line with a scoped handle")
                """;
            var drops = Find(source, "py");
            Check(drops.Select(drop => drop.Target).SequenceEqual(new[] { "outer.txt", "second.bin", "inline.txt", "suite.txt" }),
                "A proved local handle or source order was lost.");
            Check(drops[1].SourcePath == "internal.bin" && drops[1].PhysicalSource &&
                Text(drops[0]) == "The first static message.", "The handle payload was lost.");
        });
        test("TASK-024 Python 静态落盘 · 拒绝读取、注释、插值、别名和不完整内容", () =>
        {
            const string source = """
                # open("fake.txt", "w").write("Comment")
                s = '''ignore this; open("fake.txt", "w").write("String") '''
                e "open('dialogue.txt', 'w').write('RenPy dialogue')"
                object.open("object.txt", "w").write("An unrelated receiver")
                renpy.file("read-only.txt").read()
                open("only-open.txt", "wb")
                open("read.txt", "r").write("Cannot write")
                open("append.txt", "a").write("Unknown final bytes")
                open("var.txt", mode).write("Unknown mode")
                open("partial.txt", "wb").write(renpy.file("source.txt").read(10))
                open("var.txt", "w").write(s)
                open(f"{dynamic}.txt", "w").write("Unknown path")
                open("joined.txt", "w").write(f"Unknown {dynamic}")
                open(os.path.join(config.basedir, "/absolute"), "w").write("Replacement root")
                open("duo.txt", "w").write("one" + dynamic)
                data = open("reassigned.txt", "w")
                if condition:
                    data = other()
                data.write("The handle may have changed.")
                handle = open("escaped.txt", "w")
                alias = handle
                handle.write("Another operation could add content.")
                with open("two-writes.txt", "w") as multi:
                    multi.write("The first write.")
                    multi.write("The second write.")
                """;
            Check(Find(source, "rpyc").Count == 0, "A write without complete proof became a drop.");
        });
        test("TASK-024 明文 Ren'Py 静态落盘 · 识别美元行及 Python 块边界", () =>
        {
            const string source = """
                init -2 python in storage:
                    open("inside.txt", "w").write("Inside the executable block.")
                label alternate:
                    open("kag-like-example.txt", "w").write("An example on a dialogue line.")
                    $ open("inline.txt", "w").write("Inside the executable dollar statement.")
                translate french python:
                    open("inside-fr.txt", "w").write("Une note à la porte.")
                """;
            var drops = Find(source, "rpy");
            Check(drops.Select(drop => drop.Target).SequenceEqual(new[] { "inside.txt", "inline.txt", "inside-fr.txt" }),
                "Only actual Ren'Py Python regions can provide proof.");
        });
        test("TASK-024 脚本静态落盘 · 避开本地替代 API", () =>
        {
            Check(Find("def open(path, mode): pass\nopen('not-a-file.txt', 'w').write('unrelated')", "py").Count == 0,
                "A user-defined open function was accepted.");
            Check(Find("def annotate(\n    *, open: object\n):\n    open('not-a-file.txt', 'w').write('a long unrelated value')", "py").Count == 0,
                "A user-provided file handle parameter was interpreted as the builtin.");
            Check(Find("using File = Invented.File; File.WriteAllText(\"not-a-file.txt\", \"unrelated\");", "cs").Count == 0,
                "A user-defined File alias was accepted.");
            Check(Find("const fs = makeWrapper(); fs.writeFileSync('not-a-file.txt', 'unrelated');", "js").Count == 0,
                "A locally substituted Node.js filesystem object was accepted.");
            Check(Find("const fs = require('node:fs'); fs.writeFileSync('known.txt', 'recorded');", "js").Count == 1,
                "The recognized Node.js module was treated as an unrelated receiver.");
        });
        test("TASK-024 C# 静态落盘 · 文件文本、常量字节和明确复制", () =>
        {
            const string source = """
                if (reveal) {
                    File.WriteAllText(@"notes\record.txt", "The station is closing. \u2605");
                    System.IO.File.WriteAllBytes("picture.png", System.Convert.FromBase64String("AJD/"));
                    global::System.IO.File.WriteAllBytes("data.bin", new byte[] { 0x00, 0x80, 255, });
                    File.Copy(Path.Combine("assets", "rec.wav"), "player/rec.wav", false);
                }
                """;
            var drops = Find(source, ".cs");
            Check(drops.Count == 4, "Four direct System.IO writes were expected.");
            Check(drops[0].Target == @"notes\record.txt" && Text(drops[0]) == "The station is closing. ★", "The C# payload changed.");
            Check(drops[1].Literal?.SequenceEqual(new byte[] { 0x00, 0x90, 0xff }) == true &&
                drops[2].Literal?.SequenceEqual(new byte[] { 0x00, 0x80, 0xff }) == true, "Base64 or explicit byte array failed.");
            Check(drops[3].SourcePath == "assets/rec.wav" && drops[3].Target == "player/rec.wav" &&
                drops[3].PhysicalSource, "Explicit File.Copy lost its physical source.");
        });
        test("TASK-024 C# 静态落盘 · 跳过代码示例、插值、条件编译与未知接收方", () =>
        {
            const string source = """"
                // File.WriteAllText("fake.txt", "Comment");
                /* ; File.WriteAllText("fake.txt", "Block comment"); */
                var raw = """; File.WriteAllText("fake.txt", "Raw string");""";
                var interpolated = $"{ "; File.WriteAllText(\"fake.txt\", \"Nested string\");" }";
                var verbatim = @"; File.WriteAllText(""fake.txt"", ""Verbatim string"");";
                File.WriteAllText($"dynamic{suffix}.txt", "Unknown target");
                File.WriteAllBytes("data.bin", Convert.FromBase64String(value));
                other.File.WriteAllText("unknown.txt", "An unrelated receiver");
                #if false
                File.WriteAllText("uncompiled.txt", "This branch never compiles");
                #endif
                File.WriteAllText("actual.txt", "A real string has a semicolon; here.");
                """";
            var drops = Find(source, "cs");
            Check(drops.Count == 1 && drops[0].Target == "actual.txt", "A C# example or unresolved call became proof.");
        });
        test("TASK-024 TJS 静态落盘 · 归档导出和明确字节写入", () =>
        {
            const string source = """
                // Storages.copyFile("example.png", "fake.png");
                Storages.copyFile("asset/portrait.png", "outside/portrait.png", true);
                Storages.exportFile("text/message.txt", System.exePath + "outside/message.txt");
                (new BinaryStream("outside/data.bin", BinaryStream.bsWrite)).write(<% 00 7f 80 FF %>);
                (new BinaryStream("outside/message.txt", BinaryStream.bsWrite)).write("文字");
                (new BinaryStream("outside/append.bin", BinaryStream.bsAppend)).write(<% 00 40 %>);
                var pattern = /; Storages.copyFile("fake.png", "fake.png");/;
                var example = @"Test ${ '; Storages.copyFile("fake.png", "fake.png");' }";
                """;
            var drops = Find(source, "tjs");
            Check(drops.Count == 4 && drops[0].SourcePath == "asset/portrait.png" && drops[1].SourcePath == "text/message.txt" &&
                drops[1].Target == "outside/message.txt" && !drops[1].PhysicalSource, "Engine exports or literal exclusions were lost.");
            Check(drops[2].Literal?.SequenceEqual(new byte[] { 0x00, 0x7f, 0x80, 0xff }) == true, "BinaryStream octets changed.");
            Check(drops[3].Utf16Text && drops[3].Literal?.SequenceEqual(Encoding.Unicode.GetBytes("文字")) == true,
                "BinaryStream text must preserve the exact unmarked UTF-16LE content.");
        });
        test("TASK-024 KAG 静态落盘 · 只读取可执行的 iscript 块", () =>
        {
            const string source = """
                Storages.copyFile("story.txt", "fake.txt");
                ; [iscript]
                Storages.exportFile("story.txt", "comment.txt");
                [iscript]
                  Storages.copyFile("p/portrait.png", "portrait.png");
                [endscript]
                @iscript
                  Storages.exportFile("notes/record.txt", "record.txt");
                @endscript
                """;
            var drops = Find(source, "ks");
            Check(drops.Count == 2 && drops[0].Line == 5 && drops[1].Line == 8, "Evidence escaped executable KAG blocks.");
        });
        test("TASK-024 JavaScript 与 Lua 静态落盘 · 明确写入与多行注释", () =>
        {
            const string js = """
                // fs.writeFileSync("fake.txt", "Comment");
                if (something) /; fs.writeFileSync("fake.txt", "RegExp");/.test(sample);
                const nested = `Prelude ${ `inner; fs.writeFileSync("fake.txt", "Template");` }`;
                fs.writeFileSync("read-me.txt", "This message is fixed.", "utf8");
                fs.writeFileSync("read-me.bin", Buffer.from("AAEC/w==", "base64"));
                fs.writeFileSync("unknown.txt", content);
                """;
            var javascript = Find(js, "js");
            Check(javascript.Count == 2 && Text(javascript[0]) == "This message is fixed." &&
                javascript[1].Literal?.SequenceEqual(new byte[] { 0, 1, 2, 255 }) == true, "JavaScript write or lexical exclusion failed.");
            const string lua = """
                --[=[
                local fake = io.open("fake.txt", "wb")
                fake:write("Comment")
                ]=]
                local f = io.open("lua-note.txt", "w")
                f:write([=[Recorded before the last shift.]=])
                f:close()
                local f2 = io.open("lua-data.bin", "wb")
                f2:write("\x89\000\255")
                f2:close()
                io.open("read.txt", "r")
                """;
            var luaDrops = Find(lua, ".lua");
            Check(luaDrops.Count == 2 && luaDrops[0].Target == "lua-note.txt" &&
                Text(luaDrops[0]) == "Recorded before the last shift." &&
                luaDrops[1].Literal?.SequenceEqual(new byte[] { 0x89, 0, 255 }) == true, "Lua handle or literal bytes were misread.");
        });
        test("TASK-024 脚本静态落盘 · 畸形、取消和类型边界", () =>
        {
            Check(Find("open('broken.txt', 'w').write('unterminated", "py").Count == 0, "A truncated literal became evidence.");
            Check(Find("open('broken.txt', 'w').write('ok'))", "py").Count == 0, "A malformed call became evidence.");
            Check(Find("open('broken.txt', 'w').write('ok')", "txt").Count == 0, "An unrelated file suffix was accepted.");
            using var source = new CancellationTokenSource();
            source.Cancel();
            try
            {
                MetaDropSyntax.Find("open('note.txt', 'w').write('text')", "py", source.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            throw new InvalidOperationException("A pre-cancelled scan did not propagate cancellation.");
        });
    }

    private static IReadOnlyList<MetaDrop> Find(string source, string language) =>
        MetaDropSyntax.Find(source, language, CancellationToken.None);

    private static string Text(MetaDrop drop) =>
        drop.Literal == null ? "" : Encoding.UTF8.GetString(drop.Literal);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
