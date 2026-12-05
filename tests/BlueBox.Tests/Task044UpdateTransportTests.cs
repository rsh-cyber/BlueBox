using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task044UpdateTransportTests
{
    private const string Version = "0.5.28";
    private const string PackageUrl = "https://github.com/example/bluebox/releases/download/v0.5.28/update.zip";
    private static readonly byte[] PackageBytes = "signed payload"u8.ToArray();

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-044 SemVer orders numeric and prerelease identifiers", CheckVersions);
        test("TASK-044 manifest signature binds all fields and UTF-8 payload", CheckSignature);
        test("TASK-044 mirror failures fall back to the official source", CheckMirrorFallback);
        test("TASK-044 manifest downgrades, oversize responses, and timeouts fall back", CheckHttpSafety);
        test("TASK-044 selects patch, full, and permitted prerelease packages", CheckSelection);
        test("TASK-044 signed non-installable mirror manifests do not suppress a signed update", CheckNonInstallableMirrors);
        test("TASK-044 resumes across mirrors, validates, and caches the package", () => CheckResume(root));
        test("TASK-044 rejects corrupt, overlong, and unsigned packages", () => CheckCorruptPackage(root));
        test("TASK-044 cancels downloads and checks free disk space", () => CheckCancellationAndDiskSpace(root));
        test("TASK-044 keeps staging inside the install root and honors the update lock", () => CheckStagingSafety(root));
        test("TASK-044 resuming or restarting a hard-linked partial preserves its other name", () => CheckHardLinkedPartials(root));
    }

    private static void CheckVersions()
    {
        string[] sorted = ["0.5.9", "0.5.27-alpha", "0.5.27-alpha.1", "0.5.27-alpha.beta",
            "0.5.27-beta", "0.5.27-beta.2", "0.5.27-beta.11", "0.5.27-rc.1", "0.5.27", "0.5.28"];
        for (int i = 1; i < sorted.Length; i++)
            Expect(AppSemanticVersion.Parse(sorted[i - 1]).CompareTo(AppSemanticVersion.Parse(sorted[i])) < 0, sorted[i]);
        Expect(AppSemanticVersion.Parse("0.5.27+abc").CompareTo(AppSemanticVersion.Parse("0.5.27+def")) == 0,
            "build metadata changed version precedence");
        foreach (string invalid in new[] { "01.2.3", "1.2", "1.2.3.4", "1.2.3-alpha..beta", "1.2.3-01", "1.2.3\n", "1.2.3-α" })
            Expect(!AppSemanticVersion.TryParse(invalid, out _), $"accepted {invalid}");
        Expect(AppSemanticVersion.TryParse(AppUpdateService.CurrentVersion, out _) && !AppUpdateService.CurrentVersion.Contains('+'),
            "assembly version is not a stripped SemVer");
    }

    private static void CheckSignature()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        AppUpdateManifest signed = CreateManifest(key);
        string publicKey = key.ExportSubjectPublicKeyInfoPem();
        AppUpdatePackage patch = signed.PatchPackage!;
        AppUpdatePackage full = signed.FullPackage!;
        Expect(signed.VerifySignature(publicKey), "original signature failed");
        byte[] canonical = signed.BuildCanonicalPayload();
        Expect(canonical[0] == (byte)'{' && !canonical.AsSpan().Contains((byte)'\r') && canonical.AsSpan().Contains((byte)'\n'),
            "canonical payload is not UTF-8 without BOM and with LF separators");
        AppUpdateManifest signatureChanged = signed with { Signature = "anything" };
        Expect(canonical.SequenceEqual(signatureChanged.BuildCanonicalPayload()), "payload contained its signature");
        Expect(AppUpdateManifest.Parse(Serialize(signed)).VerifySignature(publicKey), "JSON round trip invalidated signature");
        Expect(!signed.VerifySignature(wrongKey.ExportSubjectPublicKeyInfoPem()), "wrong key verified");

        AppUpdateManifest[] changes = [
            signed with { SchemaVersion = 2 }, signed with { Version = "0.5.29" }, signed with { MinSupportedVersion = "0.5.24" },
            signed with { Notes = "changed\nnotes" }, signed with { PublishedAtUtc = "2026-12-04T02:00:00Z" },
            signed with { ReleasePageUrl = "https://github.com/example/changed" }, signed with { SignatureAlgorithm = "other" },
            signed with { PatchPackage = patch with { FileName = "changed.zip" } },
            signed with { PatchPackage = patch with { Url = "https://example.invalid/patch.zip" } },
            signed with { PatchPackage = patch with { Size = patch.Size + 1 } },
            signed with { PatchPackage = patch with { Sha256 = new string('0', 64) } },
            signed with { FullPackage = full with { Sha256 = new string('0', 64) } }, signed with { FullPackage = null },
        ];
        Expect(changes.All(change => !change.VerifySignature(publicKey)), "a changed manifest field verified");
        ExpectThrows<InvalidDataException>(() => (signed with { ReleasePageUrl = "https://user@example.invalid" }).Sign(key.ExportECPrivateKeyPem()));
        ExpectThrows<InvalidDataException>(() => (signed with { PatchPackage = patch with { Url = "http://example.invalid/a.zip" } }).Sign(key.ExportECPrivateKeyPem()));
        ExpectThrows<InvalidDataException>(() => (signed with { FullPackage = null, MinSupportedVersion = Version }).Sign(key.ExportECPrivateKeyPem()));
        ExpectThrows<InvalidDataException>(() => (signed with { FullPackage = null, MinSupportedVersion = "0.5.29" }).Sign(key.ExportECPrivateKeyPem()));
        Expect((signed with { MinSupportedVersion = "0.5.29" }).Sign(key.ExportECPrivateKeyPem()).VerifySignature(publicKey),
            "a full package became ineligible because of the patch minimum version");
        using ECDsa otherCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        ExpectThrows<CryptographicException>(() => signed.Sign(otherCurve.ExportECPrivateKeyPem()));
    }

    private static void CheckMirrorFallback()
    {
        const string customPrefix = "https://custom.invalid/path/";
        Expect(AppUpdateService.NormalizeMirrorPrefix(" https://custom.invalid/path ") == customPrefix, "custom prefix not normalized");
        Expect(AppUpdateService.NormalizeMirrorPrefix(" ") == "", "empty prefix not accepted");
        foreach (string invalid in new[] { "http://custom.invalid", "https://name@custom.invalid", "https://@custom.invalid", "https://custom.invalid/?", "https://custom.invalid/#", "https://custom.invalid/a\\b" })
            ExpectThrows<ArgumentException>(() => AppUpdateService.NormalizeMirrorPrefix(invalid));

        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa forged = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var handler = new StubHandler((request, _, _) => request.RequestUri!.Host switch
        {
            "custom.invalid" => Response(HttpStatusCode.BadGateway),
            "gh-proxy.com" => new(HttpStatusCode.OK) { Content = new StringContent("<html>error</html>") },
            "ghproxy.vip" => ManifestResponse(CreateManifest(forged)),
            "github.com" => ManifestResponse(CreateManifest(key)),
            _ => throw new InvalidOperationException("Unexpected host"),
        });
        using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
        AppUpdateCheckResult result = service.CheckForUpdatesAsync(mirrorPrefix: customPrefix).GetAwaiter().GetResult();
        string[] expected = [customPrefix, "https://gh-proxy.com/", "https://ghproxy.vip/", ""];
        Expect(handler.Requests.Select(r => r.Url).SequenceEqual(expected.Select(prefix => prefix + AppUpdateService.DefaultManifestUrl)),
            "sources were not attempted in the expected order");
        Expect(result.Status == AppUpdateCheckStatus.UpdateAvailable && result.SelectedPackage == result.Manifest!.PatchPackage,
            "valid upstream result did not select the signed patch");
        Expect(result.Message.Contains("502", StringComparison.Ordinal) && result.Message.Contains("JSON", StringComparison.Ordinal) &&
            result.Message.Contains("签名", StringComparison.Ordinal), "fallback diagnostics lost an earlier source error");
    }

    private static void CheckHttpSafety()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var handler = new StubHandler(async (request, _, token) =>
        {
            switch (request.RequestUri!.Host)
            {
                case "custom.invalid":
                    var redirect = Response(HttpStatusCode.Redirect);
                    redirect.Headers.Location = new Uri("http://unsafe.invalid/latest.json");
                    return redirect;
                case "gh-proxy.com":
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[512 * 1024 + 1]) };
                case "ghproxy.vip":
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("Missing timeout");
                case "github.com":
                    var safe = Response(HttpStatusCode.Redirect);
                    safe.Headers.Location = new Uri("https://assets.invalid/latest.json");
                    return safe;
                case "assets.invalid":
                    return ManifestResponse(CreateManifest(key));
                default:
                    throw new InvalidOperationException("Unexpected host");
            }
        });
        using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27",
            manifestTimeout: TimeSpan.FromMilliseconds(100));
        AppUpdateCheckResult result = service.CheckForUpdatesAsync(mirrorPrefix: "https://custom.invalid").GetAwaiter().GetResult();
        Expect(result.Status == AppUpdateCheckStatus.UpdateAvailable && handler.Requests.Count == 5, "safe redirect or fallback did not complete");
        Expect(result.Message.Contains("HTTPS", StringComparison.Ordinal) && result.Message.Contains("512", StringComparison.Ordinal) &&
            result.Message.Contains("超时", StringComparison.Ordinal), "HTTPS, limit, or timeout diagnostics missing");

        string duplicate = Encoding.UTF8.GetString(Serialize(CreateManifest(key))).Insert(1, "\"schemaVersion\":1,");
        ExpectThrows<JsonException>(() => AppUpdateManifest.Parse(Encoding.UTF8.GetBytes(duplicate)));
    }

    private static void CheckSelection()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        AppUpdateManifest stable = CreateManifest(key);
        AppUpdateManifest prerelease = (stable with { Version = "0.5.28-rc.2" }).Sign(key.ExportECPrivateKeyPem());
        AppUpdateCheckResult older = Check(stable, "0.5.25");
        Expect(older.Status == AppUpdateCheckStatus.UpdateAvailable && older.SelectedPackage == stable.FullPackage, "older version did not use full package");
        Expect(Check(stable, Version).Status == AppUpdateCheckStatus.UpToDate, "same version requested update");
        Expect(Check(prerelease, "0.5.27").Status == AppUpdateCheckStatus.PrereleaseIgnored, "stable accepted prerelease by default");
        Expect(Check(prerelease, "0.5.27", allowPrerelease: true).Status == AppUpdateCheckStatus.UpdateAvailable, "explicit prerelease ignored");
        Expect(Check(prerelease, "0.5.28-rc.1").Status == AppUpdateCheckStatus.UpdateAvailable, "prerelease channel did not stay eligible");

        AppUpdateCheckResult Check(AppUpdateManifest manifest, string current, bool allowPrerelease = false)
        {
            using var handler = new StubHandler((_, _, _) => ManifestResponse(manifest));
            using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), current);
            AppUpdateCheckResult result = service.CheckForUpdatesAsync(false, allowPrerelease: allowPrerelease).GetAwaiter().GetResult();
            Expect(handler.Requests is [{ Url: AppUpdateService.DefaultManifestUrl }], "disabled domestic mirror still requested an accelerator");
            return result;
        }
    }

    private static void CheckNonInstallableMirrors()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string privatePem = key.ExportECPrivateKeyPem();
        AppUpdateManifest stable = CreateManifest(key);
        AppUpdateManifest stale = (stable with { Version = "0.5.27" }).Sign(privatePem);
        AppUpdateManifest preview = (stable with { Version = "0.5.30-rc.1" }).Sign(privatePem);
        AppUpdateManifest incompatible = (stable with
        {
            Version = "0.5.29", MinSupportedVersion = "0.5.28", FullPackage = null,
        }).Sign(privatePem);

        AppUpdateCheckResult available = Check(stable);
        Expect(available.Status == AppUpdateCheckStatus.UpdateAvailable && available.Manifest == stable &&
            available.SelectedPackage == stable.PatchPackage, "the earlier signed responses suppressed the official update");

        AppUpdateCheckResult best = Check(stale, middleFailure: true);
        Expect(best.Status == AppUpdateCheckStatus.PrereleaseIgnored && best.Manifest == preview &&
            best.Message.Contains("502", StringComparison.Ordinal), "highest signed fallback or failure diagnostics were lost");

        AppUpdateCheckResult tie = Check(preview);
        Expect(tie.Status == AppUpdateCheckStatus.PrereleaseIgnored && tie.Manifest == preview && tie.SourceName == available.SourceName,
            "equal versions did not prefer the official fallback");

        AppUpdateCheckResult Check(AppUpdateManifest official, bool middleFailure = false)
        {
            using var handler = new StubHandler((_, index, _) => index switch
            {
                0 => ManifestResponse(stale),
                1 => ManifestResponse(preview),
                2 => middleFailure ? Response(HttpStatusCode.BadGateway) : ManifestResponse(incompatible),
                3 => ManifestResponse(official),
                _ => throw new InvalidOperationException("Unexpected additional source"),
            });
            using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
            AppUpdateCheckResult result = service.CheckForUpdatesAsync(mirrorPrefix: "https://custom.invalid").GetAwaiter().GetResult();
            Expect(handler.Requests.Count == 4, "the official manifest was not requested");
            return result;
        }
    }

    private static void CheckResume(string root)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        AppUpdateManifest manifest = CreateManifest(key);
        string target = MakeTarget(root);
        string part = Path.Combine(target, "Data", "updates", "staging", $"{Version}-patch.zip.part");
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllBytes(part, PackageBytes[..4]);
        using var handler = new StubHandler((_, index, _) => index switch
        {
            0 => RangeResponse(PackageBytes[4..], 4, PackageBytes.Length, total: PackageBytes.Length + 1),
            1 => RangeResponse(PackageBytes[4..8], 4, 8, PackageBytes.Length),
            2 => RangeResponse(PackageBytes[8..], 8, PackageBytes.Length, PackageBytes.Length),
            _ => throw new InvalidOperationException("Verified package should be cached"),
        });
        using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
        string completed = service.DownloadPackageAsync(Available(manifest), target).GetAwaiter().GetResult();
        Expect(completed == part[..^5] && !File.Exists(part) && File.ReadAllBytes(completed).SequenceEqual(PackageBytes), "verified package was not promoted");
        Expect(handler.Requests.Select(r => r.Range).SequenceEqual(new[] { "bytes=4-", "bytes=4-", "bytes=8-" }), "incorrect requested resume offsets");
        Expect(service.DownloadPackageAsync(Available(manifest), target).GetAwaiter().GetResult() == completed && handler.Requests.Count == 3,
            "verified cached result missed");
    }

    private static void CheckCorruptPackage(string root)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        AppUpdateManifest manifest = CreateManifest(key);
        string target = MakeTarget(root);
        string stage = Path.Combine(target, "Data", "updates", "staging");
        using var handler = new StubHandler((_, index, _) => index switch
        {
            0 => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[PackageBytes.Length]) },
            1 => new(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekableBody(new byte[PackageBytes.Length + 1])) },
            2 => new(HttpStatusCode.OK) { Content = new ByteArrayContent(PackageBytes) },
            _ => throw new InvalidOperationException("unexpected download"),
        });
        using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
        var tampered = Available(manifest) with { SelectedPackage = manifest.PatchPackage! with { Sha256 = new string('0', 64) } };
        ExpectThrows<InvalidDataException>(() => service.DownloadPackageAsync(tampered, target).GetAwaiter().GetResult());
        Expect(handler.Requests.Count == 0 && !Directory.Exists(stage), "untrusted package changed local state or contacted server");
        string completed = service.DownloadPackageAsync(Available(manifest), target).GetAwaiter().GetResult();
        Expect(handler.Requests.Count == 3 && File.ReadAllBytes(completed).SequenceEqual(PackageBytes) && !File.Exists(completed + ".part"),
            "corrupt data should be discarded and fall back");

        File.Delete(completed);
        using var wrongHandler = new StubHandler((_, _, _) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[PackageBytes.Length]) });
        using var wrongService = new AppUpdateService(wrongHandler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
        ExpectThrows<IOException>(() => wrongService.DownloadPackageAsync(Available(manifest), target, false).GetAwaiter().GetResult());
        Expect(!File.Exists(completed) && !File.Exists(completed + ".part"), "bad package was kept");
    }

    private static void CheckCancellationAndDiskSpace(string root)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        AppUpdateManifest manifest = CreateManifest(key);
        string target = MakeTarget(root);
        using var never = new StubHandler((_, _, _) => Response(HttpStatusCode.BadGateway));
        using var outOfSpace = new AppUpdateService(never, key.ExportSubjectPublicKeyInfoPem(), "0.5.27", readAvailableFreeSpace: _ => PackageBytes.Length);
        ExpectThrows<IOException>(() => outOfSpace.DownloadPackageAsync(Available(manifest), target).GetAwaiter().GetResult());
        Expect(never.Requests.Count == 0, "disk reserve omitted");

        using var cancellation = new CancellationTokenSource();
        using var handler = new StubHandler(async (_, _, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Missing cancellation");
        });
        using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
        ExpectThrows<OperationCanceledException>(() => service.DownloadPackageAsync(Available(manifest), target,
            cancellationToken: cancellation.Token).GetAwaiter().GetResult());
        Expect(handler.Requests.Count == 1, "external cancellation incorrectly tried the next source");
    }

    private static void CheckStagingSafety(string root)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        AppUpdateManifest manifest = CreateManifest(key);
        string target = MakeTarget(root);
        string updates = Path.Combine(target, "Data", "updates");
        Directory.CreateDirectory(updates);
        using var handler = new StubHandler((_, _, _) => Response(HttpStatusCode.BadGateway));
        using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
        using (var held = new FileStream(Path.Combine(updates, "update.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            ExpectThrows<IOException>(() => service.DownloadPackageAsync(Available(manifest), target).GetAwaiter().GetResult());
            Expect(!Directory.Exists(Path.Combine(updates, "staging")), "contention still created staging files");
        }

        string pendingTransaction = Path.Combine(updates, "transaction.json");
        File.WriteAllText(pendingTransaction, "{}");
        ExpectThrows<InvalidDataException>(() => service.DownloadPackageAsync(Available(manifest), target).GetAwaiter().GetResult());
        Expect(handler.Requests.Count == 0 && !Directory.Exists(Path.Combine(updates, "staging")), "download ignored the pending recovery");
        File.Delete(pendingTransaction);

        string junction = Path.Combine(updates, "staging");
        string sibling = MakeTarget(root);
        if (OperatingSystem.IsWindows())
            CreateWindowsLink("/J", junction, sibling);
        else
            Directory.CreateSymbolicLink(junction, sibling);
        try
        {
            ExpectThrows<ArgumentException>(() => service.DownloadPackageAsync(Available(manifest), target).GetAwaiter().GetResult());
            Expect(handler.Requests.Count == 0 && !Directory.EnumerateFileSystemEntries(sibling).Any(), "staging junction was traversed");
        }
        finally
        {
            Directory.Delete(junction);
        }
    }

    private static void CheckHardLinkedPartials(string root)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        AppUpdateManifest manifest = CreateManifest(key);
        byte[] prefix = PackageBytes[..4];

        foreach (bool resume in new[] { false, true })
        {
            string target = MakeTarget(root);
            string stage = Path.Combine(target, "Data", "updates", "staging");
            Directory.CreateDirectory(stage);
            string part = Path.Combine(stage, $"{Version}-patch.zip.part");
            string original = Path.Combine(target, "original.bin");
            File.WriteAllBytes(original, prefix);
            CreateWindowsLink("/H", part, original);

            using var handler = new StubHandler((_, _, _) => resume
                ? RangeResponse(PackageBytes[4..], 4, PackageBytes.Length, PackageBytes.Length)
                : new(HttpStatusCode.OK) { Content = new ByteArrayContent(PackageBytes) });
            using var service = new AppUpdateService(handler, key.ExportSubjectPublicKeyInfoPem(), "0.5.27");
            string completed = service.DownloadPackageAsync(Available(manifest), target, preferDomesticMirror: false).GetAwaiter().GetResult();
            Expect(File.ReadAllBytes(completed).SequenceEqual(PackageBytes) && File.ReadAllBytes(original).SequenceEqual(prefix),
                "download changed the other name for the partial file");
            Expect(handler.Requests.Count == 1 && handler.Requests[0].Range == "bytes=4-" && !File.Exists(part) &&
                Directory.EnumerateFiles(stage).SequenceEqual(new[] { completed }), "verified update was not resumed and atomically staged");
        }
    }

    private static void CreateWindowsLink(string type, string link, string target)
    {
        var command = new ProcessStartInfo("cmd.exe", $"/d /c mklink {type} \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(command) ?? throw new InvalidOperationException("Could not start the link fixture command");
        Expect(process.WaitForExit(5000) && process.ExitCode == 0, "could not create the link fixture");
    }

    private static AppUpdateManifest CreateManifest(ECDsa key)
    {
        string hash = Convert.ToHexString(SHA256.HashData(PackageBytes));
        return new AppUpdateManifest
        {
            Version = Version,
            PublishedAtUtc = "2026-12-04T01:00:00Z",
            Notes = "更新笔记\r\n第二行",
            ReleasePageUrl = "https://github.com/example/bluebox/releases/tag/v0.5.28",
            MinSupportedVersion = "0.5.26",
            PatchPackage = new("更新.zip", PackageUrl, PackageBytes.Length, hash),
            FullPackage = new("完整.zip", PackageUrl.Replace("update.zip", "full.zip", StringComparison.Ordinal), PackageBytes.Length, hash),
        }.Sign(key.ExportECPrivateKeyPem());
    }

    private static AppUpdateCheckResult Available(AppUpdateManifest manifest) =>
        new(AppUpdateCheckStatus.UpdateAvailable, "0.5.27", manifest, manifest.PatchPackage, "test", "");

    private static byte[] Serialize(AppUpdateManifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest);
    private static HttpResponseMessage ManifestResponse(AppUpdateManifest manifest) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(Serialize(manifest)) };

    private static HttpResponseMessage Response(HttpStatusCode status) => new(status);

    private static HttpResponseMessage RangeResponse(byte[] bytes, long start, long end, long total)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end - 1, total);
        return response;
    }

    private static string MakeTarget(string root)
    {
        string path = Path.Combine(root, "transport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void ExpectThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal StubHandler(Func<HttpRequestMessage, int, CancellationToken, HttpResponseMessage> respond)
            : this((request, index, token) => Task.FromResult(respond(request, index, token))) { }

        internal List<(string Url, string? Range)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Range?.ToString()));
            return respond(request, Requests.Count - 1, cancellationToken);
        }
    }

    private sealed class NonSeekableBody(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }
}
