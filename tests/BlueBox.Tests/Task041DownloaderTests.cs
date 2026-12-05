using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using BlueBox.Core;

internal static class Task041DownloaderTests
{
    private static readonly byte[] Payload = "GGUF-TASK-041-synthetic-model-data"u8.ToArray();

    public static void Run(string root, Action<string, Action> check)
    {
        string work = Path.Combine(root, "task041-downloader", Guid.NewGuid().ToString("N"));

        check("TASK-041 同一下载源在断流和提前 EOF 后从已写入的字节续传", () =>
        {
            var (catalog, model) = Fixture(work, "same-source");
            var requests = new List<long?>();
            var progress = new List<LocalDownloadProgress>();
            using var downloader = Downloader((request, _) =>
            {
                requests.Add(Offset(request));
                Check(request.RequestUri!.OriginalString == model.Sources[0].Url, "重连没有重新请求原镜像 URL。");
                return Task.FromResult(requests.Count switch
                {
                    1 => Reply(0, new PrefixStream(Payload[..7], StreamEnd.Disconnect)),
                    2 => Reply(7, new PrefixStream(Payload[7..13])),
                    _ => Reply(13),
                });
            });

            string path = Download(downloader, catalog, model, progress.Add);
            Check(requests.SequenceEqual(new long?[] { null, 7, 13 }), "断流或提前 EOF 后丢失了断点。");
            Check(progress.Count(p => p.Stage.Contains("重试断点续传", StringComparison.Ordinal)) == 2,
                "两次自动续传都应有重试状态。");
            CheckComplete(catalog, model, path);
        });

        check("TASK-041 响应头和逐块读取独立空闲超时，重连可继续下载", () =>
        {
            var (catalog, model) = Fixture(work, "stalls");
            var requests = new List<long?>();
            var progress = new List<LocalDownloadProgress>();
            using var downloader = Downloader(async (request, token) =>
            {
                requests.Add(Offset(request));
                if (requests.Count == 1)
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return requests.Count == 2 ? Reply(0, new PrefixStream(Payload[..8], StreamEnd.Stall)) : Reply(8);
            }, stallTimeout: TimeSpan.FromMilliseconds(150));

            string path = Download(downloader, catalog, model, progress.Add);
            Check(requests.SequenceEqual(new long?[] { null, null, 8 }), "响应头重试或正文超时断点错误。");
            Check(progress.Count(p => p.Stage.Contains("下载连接超时无响应", StringComparison.Ordinal)) == 2,
                "响应头和正文超时没有分别报告。");
            CheckComplete(catalog, model, path);
        });

        check("TASK-041 持续前进的断流重试可超过默认连续失败上限", () =>
        {
            var (catalog, model) = Fixture(work, "forward-progress");
            var requests = new List<long?>();
            const int drops = 9;
            using var downloader = Downloader((request, _) =>
            {
                long? range = Offset(request);
                requests.Add(range);
                int start = (int)range.GetValueOrDefault();
                return Task.FromResult(requests.Count <= drops
                    ? Reply(start, new PrefixStream(Payload[start..(start + 2)], StreamEnd.Disconnect))
                    : Reply(start));
            });

            string path = Download(downloader, catalog, model);
            Check(requests.Count == drops + 1 && requests[0] is null &&
                requests.Skip(1).SequenceEqual(Enumerable.Range(1, drops).Select(i => (long?)(2 * i))),
                "有前进的重试被误算为连续失败。");
            CheckComplete(catalog, model, path);
        });

        check("TASK-041 单源总重连上限可阻止一字节循环并保住断点", () =>
        {
            var (catalog, model) = Fixture(work, "reconnect-limit");
            int requests = 0;
            using var downloader = Downloader((request, _) =>
            {
                requests++;
                int start = (int)Offset(request).GetValueOrDefault();
                return Task.FromResult(Reply(start, new PrefixStream(Payload[start..(start + 1)], StreamEnd.Disconnect)));
            }, maxReconnects: 3);

            Throws<IOException>(() => Download(downloader, catalog, model));
            Check(requests == 4 && File.ReadAllBytes(catalog.GetPartialFilePath(model)).SequenceEqual(Payload[..4]) &&
                !File.Exists(catalog.GetModelFilePath(model)), "重连总上限或失败后的断点不正确。");
        });

        check("TASK-041 无进展的暂态 HTTP 失败耗尽短重试预算后切换镜像", () =>
        {
            var (catalog, model) = Fixture(work, "no-progress-limit");
            model = WithBackup(model);
            var requests = new List<string>();
            using var downloader = Downloader((request, _) =>
            {
                string host = request.RequestUri!.Host;
                requests.Add(host);
                return Task.FromResult(host == "primary.test" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Reply(0));
            }, maxConsecutiveFailures: 2);

            string path = Download(downloader, catalog, model);
            Check(requests.SequenceEqual(new[] { "primary.test", "primary.test", "primary.test", "backup.test" }),
                "连续无进展暂态故障的重试次数不正确。");
            CheckComplete(catalog, model, path);
        });

        check("TASK-041 错位的 Content-Range 不写入分片，按原偏移重试", () =>
        {
            var (catalog, model) = Fixture(work, "wrong-range-start");
            int requests = 0;
            string part = SeedPartial(catalog, model, 7);
            using var downloader = Downloader((request, _) =>
            {
                requests++;
                Check(Offset(request) == 7 && File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "错误响应改写了 .part。");
                return Task.FromResult(requests == 1 ? Reply(6) : Reply(7));
            });

            string path = Download(downloader, catalog, model);
            Check(requests == 2, "错位的 206 没有触发同源重试。");
            CheckComplete(catalog, model, path);
        });

        check("TASK-041 Content-Range 总长度不符立即换源并保留已有分片", () =>
        {
            var (catalog, model) = Fixture(work, "wrong-range-total");
            model = WithBackup(model);
            string part = SeedPartial(catalog, model, 7);
            var requests = new List<string>();
            using var downloader = Downloader((request, _) =>
            {
                string host = request.RequestUri!.Host;
                requests.Add(host);
                Check(Offset(request) == 7 && File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "分片在错误长度响应后改变。");
                HttpResponseMessage reply = Reply(7);
                if (host == "primary.test")
                    reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(7, Payload.Length - 1, Payload.Length + 1);
                return Task.FromResult(reply);
            });

            string path = Download(downloader, catalog, model);
            Check(requests.SequenceEqual(new[] { "primary.test", "backup.test" }), "总长度不符的镜像继续被请求。");
            CheckComplete(catalog, model, path);
        });

        check("TASK-041 拒绝超出声明长度的正文并回退本次写入，完整分片捷径不会放过它", () =>
        {
            foreach (bool useRange in new[] { true, false })
            {
                var (catalog, model) = Fixture(work, useRange ? "overrun-partial" : "overrun-full");
                model = WithBackup(model with { ExpectedSha256 = "" });
                string part = SeedPartial(catalog, model, 7);
                int bodyStart = useRange ? 7 : 0;
                int requests = 0;
                using var downloader = Downloader((request, _) =>
                {
                    if (++requests == 1)
                    {
                        Check(Offset(request) == 7, "测试请求未从已有分片开始。");
                        return Task.FromResult(Reply(bodyStart, new PrefixStream(Payload[bodyStart..], StreamEnd.Overrun)));
                    }

                    Check(request.RequestUri!.Host == "backup.test" && Offset(request) == 7 &&
                        File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "超限响应的已写入内容未回退至原断点。");
                    return Task.FromResult(Reply(7));
                });

                string path = Download(downloader, catalog, model);
                Check(requests == 2, "超限响应被误当作已完成的分片。");
                CheckComplete(catalog, model, path);
            }
        });

        check("TASK-041 忽略 Range 的 200 提前 EOF 或停滞时保留原断点并继续使用 Range", () =>
        {
            foreach (StreamEnd end in new[] { StreamEnd.Complete, StreamEnd.Stall })
            {
                var (catalog, model) = Fixture(work, "ignored-range-" + end);
                string part = SeedPartial(catalog, model, 7);
                var requests = new List<long?>();
                var progress = new List<LocalDownloadProgress>();
                using var downloader = Downloader((request, _) =>
                {
                    requests.Add(Offset(request));
                    Check(File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "忽略 Range 的响应覆盖了原断点。");
                    HttpResponseMessage reply = requests.Count == 1 ? Reply(0, new PrefixStream(Payload[..3], end)) : Reply(7);
                    if (end == StreamEnd.Complete && requests.Count == 1)
                        reply.Content.Headers.ContentLength = null;
                    return Task.FromResult(reply);
                }, stallTimeout: TimeSpan.FromMilliseconds(150));

                CheckComplete(catalog, model, Download(downloader, catalog, model, progress.Add));
                Check(requests.SequenceEqual(new long?[] { 7, 7 }) && progress.All(p => p.DownloadedBytes >= 7),
                    "从头核对期间，续传偏移或已保存字节进度倒退了。");
            }
        });

        check("TASK-041 等待响应头时出现的有效分片按新偏移重试", () =>
        {
            var (catalog, model) = Fixture(work, "concurrent-resume");
            string part = catalog.GetPartialFilePath(model);
            var requests = new List<long?>();
            using var downloader = Downloader((request, _) =>
            {
                requests.Add(Offset(request));
                if (requests.Count == 1)
                {
                    File.WriteAllBytes(part, Payload[..7]);
                    return Task.FromResult(Reply(0, new PrefixStream(Payload[..3])));
                }
                Check(File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "等待响应期间写入的有效分片被截断。");
                return Task.FromResult(Reply(7));
            });

            CheckComplete(catalog, model, Download(downloader, catalog, model));
            Check(requests.SequenceEqual(new long?[] { null, 7 }), "请求未按新分片长度续传。");
        });

        check("TASK-041 完整响应前缀不匹配时拒绝该源并保留分片", () =>
        {
            var (catalog, model) = Fixture(work, "mismatched-replay");
            string part = SeedPartial(catalog, model, 7);
            byte[] wrongPayload = (byte[])Payload.Clone();
            wrongPayload[2] ^= 1;
            var requests = new List<string>();
            using var downloader = Downloader((request, _) =>
            {
                string host = request.RequestUri!.Host;
                requests.Add(host);
                Check(Offset(request) == 7 && File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "前缀不匹配后原断点被改写。");
                return Task.FromResult(host == "primary.test" ? Reply(0, new PrefixStream(wrongPayload)) : Reply(7));
            });

            IOException error = Throws<IOException>(() => Download(downloader, catalog, model));
            Check(error.Message.Contains("前缀", StringComparison.Ordinal) && error.Message.Contains("不一致", StringComparison.Ordinal) &&
                requests.SequenceEqual(new[] { "primary.test" }) && File.ReadAllBytes(part).SequenceEqual(Payload[..7]),
                "没有明确报告前缀不一致或没有保留断点。");

            requests.Clear();
            var progress = new List<LocalDownloadProgress>();
            CheckComplete(catalog, model, Download(downloader, catalog, WithBackup(model), progress.Add));
            Check(requests.SequenceEqual(new[] { "primary.test", "backup.test" }) &&
                progress.Any(p => p.SourceName == "主镜像" && p.Stage.Contains("前缀", StringComparison.Ordinal) &&
                    p.Stage.Contains("不一致", StringComparison.Ordinal)), "前缀冲突的镜像没有报告原因或及时回退。");
        });

        check("TASK-041 拒绝非 200/206 和已知长度错误的客服页响应，避免覆盖分片", () =>
        {
            foreach (HttpStatusCode status in new[] { HttpStatusCode.Created, HttpStatusCode.OK })
            {
                var (catalog, model) = Fixture(work, "not-download-" + status);
                model = WithBackup(model);
                string part = SeedPartial(catalog, model, 7);
                var requests = new List<string>();
                using var downloader = Downloader((request, _) =>
                {
                    string host = request.RequestUri!.Host;
                    requests.Add(host);
                    Check(Offset(request) == 7 && File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "非下载响应改写了已保存的分片。");
                    return Task.FromResult(host == "primary.test"
                        ? new HttpResponseMessage(status) { Content = new ByteArrayContent(status == HttpStatusCode.OK ? Payload[..3] : Payload) }
                        : Reply(7));
                });

                CheckComplete(catalog, model, Download(downloader, catalog, model));
                Check(requests.SequenceEqual(new[] { "primary.test", "backup.test" }), "非下载响应未因状态或长度错误立即拒绝。");
            }
        });

        check("TASK-041 HTTP 404 不消耗同源重连次数", () =>
        {
            var (catalog, model) = Fixture(work, "not-found");
            model = WithBackup(model);
            var requests = new List<string>();
            using var downloader = Downloader((request, _) =>
            {
                string host = request.RequestUri!.Host;
                requests.Add(host);
                return Task.FromResult(host == "primary.test" ? new HttpResponseMessage(HttpStatusCode.NotFound) : Reply(0));
            });

            string path = Download(downloader, catalog, model);
            Check(requests.SequenceEqual(new[] { "primary.test", "backup.test" }), "HTTP 404 没有立即换源。");
            CheckComplete(catalog, model, path);
        });

        check("TASK-041 416 后同一断点保持完整请求，只有新写入字节才恢复 Range", () =>
        {
            (string Name, int? Delivered, bool HeaderFailure)[] scenarios =
            [
                ("complete", null, false),
                ("prefix-eof", 3, false),
                ("header-drop", null, true),
                ("advanced-eof", 13, false),
            ];
            foreach (var scenario in scenarios)
            {
                var (catalog, model) = Fixture(work, "full-fallback-" + scenario.Name);
                string part = SeedPartial(catalog, model, 7);
                var requests = new List<long?>();
                bool advanced = scenario.Delivered is > 7;
                using var downloader = Downloader((request, _) =>
                {
                    requests.Add(Offset(request));
                    int savedBytes = requests.Count > 2 && advanced ? 13 : 7;
                    Check(File.ReadAllBytes(part).SequenceEqual(Payload[..savedBytes]), "416 回退期间丢失了已保存的分片数据。");
                    if (requests.Count == 2 && scenario.HeaderFailure)
                        return Task.FromException<HttpResponseMessage>(new HttpRequestException("模拟接收响应头时断流"));
                    return Task.FromResult(requests.Count switch
                    {
                        1 => new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable),
                        2 => scenario.Delivered is int delivered ? Reply(0, new PrefixStream(Payload[..delivered])) : Reply(0),
                        _ => Reply(advanced ? 13 : 0),
                    });
                });

                string path = Download(downloader, catalog, model);
                long?[] expected = scenario.Delivered is null && !scenario.HeaderFailure ? [7, null] : [7, null, advanced ? 13 : null];
                Check(requests.SequenceEqual(expected), "HTTP 416 后整文件请求或重连的偏移错误：" + scenario.Name);
                CheckComplete(catalog, model, path);
            }
        });

        check("TASK-041 磁盘空间预检按剩余下载字节加 64 MiB 保留空间计费", () =>
        {
            var (catalog, model) = Fixture(work, "disk-space");
            string part = SeedPartial(catalog, model, 7);
            long required = Payload.Length - 7 + 64L * 1024 * 1024;
            long available = required - 1;
            int requests = 0;
            using var downloader = Downloader((request, _) =>
            {
                requests++;
                Check(Offset(request) == 7, "空间足够后续传偏移错误。");
                return Task.FromResult(Reply(7));
            }, readAvailableFreeSpace: directory =>
            {
                Check(directory == catalog.ModelsDirectory, "未在模型目录对应磁盘执行预检。");
                return available;
            });

            IOException error = Throws<IOException>(() => Download(downloader, catalog, model));
            Check(error.Message.Contains("磁盘空间不足", StringComparison.Ordinal) &&
                error.Message.Contains($"{required:N0}", StringComparison.Ordinal) &&
                error.Message.Contains($"{available:N0}", StringComparison.Ordinal) && requests == 0 &&
                File.ReadAllBytes(part).SequenceEqual(Payload[..7]), "磁盘空间不足时仍请求或未报告所需空间和可用空间。");
            available = required;
            CheckComplete(catalog, model, Download(downloader, catalog, model));
        });

        check("TASK-041 调用方暂停下载不报告超时或试图重连，保留最后写入的分片", () =>
        {
            var (catalog, model) = Fixture(work, "pause");
            model = WithBackup(model);
            using var cts = new CancellationTokenSource();
            int requests = 0;
            var progress = new List<LocalDownloadProgress>();
            using var downloader = Downloader((_, _) =>
            {
                requests++;
                return Task.FromResult(Reply(0, new PrefixStream(Payload[..8], StreamEnd.Stall, cts.Cancel)));
            });

            Throws<OperationCanceledException>(() => Download(downloader, catalog, model, progress.Add, cts.Token));
            Check(requests == 1 && progress.All(p => !p.Stage.Contains("重试", StringComparison.Ordinal)) &&
                File.ReadAllBytes(catalog.GetPartialFilePath(model)).SequenceEqual(Payload[..8]) &&
                !File.Exists(catalog.GetModelFilePath(model)), "暂停被误判为网络失败或损坏了断点。");
        });

        check("TASK-041 精确长度的现有分片必须通过 SHA-256 后才成为正式模型", () =>
        {
            using var downloader = Downloader((_, _) => throw new Exception("完整长度的分片应先在本地校验。"));
            var (validCatalog, validModel) = Fixture(work, "valid-complete-part");
            SeedPartial(validCatalog, validModel, Payload.Length);
            CheckComplete(validCatalog, validModel, Download(downloader, validCatalog, validModel));

            var (corruptCatalog, corruptModel) = Fixture(work, "corrupt-complete-part");
            string corruptPart = SeedPartial(corruptCatalog, corruptModel, Payload.Length);
            byte[] corruptPayload = (byte[])Payload.Clone();
            corruptPayload[^1] ^= 1;
            File.WriteAllBytes(corruptPart, corruptPayload);
            InvalidDataException error = Throws<InvalidDataException>(() => Download(downloader, corruptCatalog, corruptModel));
            Check(error.Message.Contains("SHA-256", StringComparison.Ordinal) && !File.Exists(corruptPart) &&
                !File.Exists(corruptCatalog.GetModelFilePath(corruptModel)), "与目录长度一致的坏分片通过了完整性校验。");
        });

        check("TASK-041 自定义模型清单原子替换避开旧临时文件并在失败后清理", () =>
        {
            var (catalog, _) = Fixture(work, "custom-manifest");
            Directory.CreateDirectory(catalog.ModelsDirectory);
            string manifest = Path.Combine(catalog.ModelsDirectory, "local-models.json");
            string legacyTemp = manifest + ".tmp";
            string custom = Path.Combine(catalog.PortableRoot, "custom.gguf");
            File.WriteAllText(legacyTemp, "occupied");
            File.WriteAllBytes(custom, Payload);
            LocalModelEntry imported = catalog.ImportCustomModel(custom);
            Check(catalog.FindById(imported.Id)?.CustomFilePath == custom && File.ReadAllText(legacyTemp) == "occupied",
                "导入没有提交清单或覆盖了旧版临时路径。");

            File.Delete(manifest);
            Directory.CreateDirectory(manifest);
            Exception? failure = null;
            try { catalog.ImportCustomModel(custom); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failure = error; }
            Check(failure is not null && Directory.Exists(manifest) &&
                !Directory.EnumerateFiles(catalog.ModelsDirectory, "local-models.json.*.tmp").Any() && File.Exists(custom),
                "清单替换失败后仍残留暂存文件或改写了导入源。");
        });
    }

    private static (LocalTranslationCatalog Catalog, LocalModelEntry Model) Fixture(string root, string name)
    {
        var catalog = new LocalTranslationCatalog(Path.Combine(root, name));
        var model = new LocalModelEntry(name, name, "测试", name + ".gguf", Payload.Length,
            Convert.ToHexString(SHA256.HashData(Payload)), "galgame-general", [new("主镜像", "https://primary.test/model.gguf", true)]);
        return (catalog, model);
    }

    private static long? Offset(HttpRequestMessage request) => request.Headers.Range?.Ranges.Single().From;

    private static LocalModelEntry WithBackup(LocalModelEntry model) => model with
    {
        Sources = [.. model.Sources, new("备用镜像", "https://backup.test/model.gguf", false)],
    };

    private static string SeedPartial(LocalTranslationCatalog catalog, LocalModelEntry model, int bytes)
    {
        Directory.CreateDirectory(catalog.ModelsDirectory);
        string path = catalog.GetPartialFilePath(model);
        File.WriteAllBytes(path, Payload[..bytes]);
        return path;
    }

    private static LocalModelDownloader Downloader(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        TimeSpan? stallTimeout = null, int maxConsecutiveFailures = 6, int maxReconnects = 32,
        Func<string, long?>? readAvailableFreeSpace = null) =>
        new(new StubHandler(respond), stallTimeout ?? TimeSpan.FromSeconds(5), TimeSpan.Zero,
            maxConsecutiveFailures, maxReconnects, readAvailableFreeSpace);

    private static HttpResponseMessage Reply(int start, Stream? stream = null)
    {
        var reply = new HttpResponseMessage(start == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            Content = stream is null ? new ByteArrayContent(Payload[start..]) : new StreamContent(stream),
        };
        reply.Content.Headers.ContentLength = Payload.Length - start;
        if (start > 0)
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, Payload.Length - 1, Payload.Length);
        return reply;
    }

    private static string Download(LocalModelDownloader downloader, LocalTranslationCatalog catalog, LocalModelEntry model,
        Action<LocalDownloadProgress>? progress = null, CancellationToken cancellationToken = default) =>
        downloader.DownloadAsync(catalog, model, true, progress, cancellationToken).GetAwaiter().GetResult();

    private static void CheckComplete(LocalTranslationCatalog catalog, LocalModelEntry model, string path)
    {
        Check(path == catalog.GetModelFilePath(model) && File.ReadAllBytes(path).SequenceEqual(Payload) &&
            !File.Exists(catalog.GetPartialFilePath(model)), "已校验的完整模型未正确落盘。");
    }

    private static void Check(bool condition, string error)
    {
        if (!condition) throw new Exception(error);
    }

    private static T Throws<T>(Action run) where T : Exception
    {
        try { run(); }
        catch (T error) { return error; }
        throw new Exception($"未抛出预期异常 {typeof(T).Name}。");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private enum StreamEnd { Complete, Disconnect, Stall, Overrun }

    private sealed class PrefixStream(byte[] prefix, StreamEnd end = StreamEnd.Complete, Action? onEnd = null) : MemoryStream(prefix, writable: false)
    {
        private bool _wroteExtraByte;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0) return read;
            onEnd?.Invoke();
            if (end == StreamEnd.Disconnect) throw new IOException("模拟 TCP 断开");
            if (end == StreamEnd.Stall) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            if (end == StreamEnd.Overrun && !_wroteExtraByte)
            {
                _wroteExtraByte = true;
                buffer.Span[0] = 0xCC;
                return 1;
            }
            return 0;
        }
    }
}
