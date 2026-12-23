using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

namespace BlueBox.Tests;

internal static class PluginMarketplaceTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class CancelMidwayStream(int total, CancellationTokenSource cts) : Stream
    {
        private int _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => total;
        public override long Position { get => _sent; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_sent == 0)
            {
                int n = Math.Min(1024, count);
                _sent += n;
                return n;
            }
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
            return 0;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent == 0)
            {
                int n = Math.Min(1024, buffer.Length);
                _sent += n;
                return ValueTask.FromResult(n);
            }
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        using var keyPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string privatePem = keyPair.ExportPkcs8PrivateKeyPem();
        string publicPem = keyPair.ExportSubjectPublicKeyInfoPem();

        string MakeDir(string name)
        {
            string dir = Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void ExpectThrows<TException>(Action action, string message) where TException : Exception
        {
            try { action(); }
            catch (TException) { return; }
            throw new Exception("Expected " + typeof(TException).Name + ": " + message);
        }

        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        string CreateSignedPluginZip(
            string destZip,
            string id,
            string version,
            string riskLevel,
            Dictionary<string, byte[]> files,
            string? minAppVersion = "1.2.2-snapshot",
            string? maxAppVersion = null,
            bool tamperFileAfterManifest = false,
            bool addExtraUnsignedFile = false,
            bool addSymlinkEntry = false,
            string? badRelativePath = null,
            string? overrideSignature = null)
        {
            var entries = files.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new PluginFileEntry
            {
                Path = kv.Key,
                Bytes = kv.Value.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(kv.Value)).ToLowerInvariant()
            }).ToArray();

            var unsigned = new PluginPackageManifest
            {
                SchemaVersion = 1,
                KeyId = PluginPackageManifest.DefaultKeyId,
                Id = id,
                Name = "Test Plugin " + id,
                Summary = "Signed test extension",
                Version = version,
                MinAppVersion = minAppVersion ?? "1.3.0",
                MaxAppVersion = maxAppVersion,
                Category = riskLevel == PluginRiskLevels.Experimental ? PluginCategories.Experimental : PluginCategories.Codec,
                License = "MIT",
                LicenseUrl = "https://example.com/license",
                SourceOfferUrl = "https://example.com/source",
                RiskLevel = riskLevel,
                RiskWarnings = PluginRiskLevels.RequiresRiskConsent(riskLevel)
                    ? ["可能触发杀软误报，仅限本人合法持有的非 DRM 本地作品。"]
                    : [],
                Capabilities = ["test-cap-" + id],
                Files = entries,
                SignatureAlgorithm = PluginPackageManifest.SupportedSignatureAlgorithm,
                Signature = ""
            };
            var signed = overrideSignature is null ? unsigned.Sign(privatePem) : unsigned with { Signature = overrideSignature };
            byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(signed, DataJson.Options);

            using (var fs = new FileStream(destZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                var mEntry = zip.CreateEntry(PluginPackageManifest.FileName);
                using (var ms = mEntry.Open()) ms.Write(manifestBytes);

                foreach (var (rel, data) in files)
                {
                    string name = badRelativePath ?? rel;
                    var e = zip.CreateEntry(name);
                    if (addSymlinkEntry) e.ExternalAttributes = (0xA000 << 16);
                    using var es = e.Open();
                    if (tamperFileAfterManifest && data.Length > 0)
                    {
                        byte[] copy = (byte[])data.Clone();
                        copy[0] ^= 0xFF;
                        es.Write(copy);
                    }
                    else
                    {
                        es.Write(data);
                    }
                }
                if (addExtraUnsignedFile)
                {
                    var extra = zip.CreateEntry("rogue.dll");
                    using var es = extra.Open();
                    es.Write("evil"u8);
                }
            }
            return destZip;
        }

        test("Plugins / signature domain separation rejects cross-protocol replay from latest.json", () =>
        {
            var emptyCatalog = new PluginCatalogManifest
            {
                SchemaVersion = 1,
                KeyId = PluginCatalogManifest.DefaultKeyId,
                PublishedAtUtc = "2026-12-23T00:00:00Z",
                Plugins = [],
                SignatureAlgorithm = PluginCatalogManifest.SupportedSignatureAlgorithm,
                Signature = ""
            }.Sign(privatePem);

            Check(emptyCatalog.VerifySignature(publicPem), "Valid empty catalog signature failed.");

            // Sign an AppUpdateManifest with the SAME P-256 private key and verify its signature cannot verify a catalog.
            var appUpdate = new AppUpdateManifest
            {
                SchemaVersion = 1,
                Version = "1.3.0",
                PublishedAtUtc = "2026-12-23T00:00:00Z",
                Notes = "release",
                ReleasePageUrl = "https://github.com/rsh-cyber/BlueBox/releases/tag/v1.3.0",
                PatchPackage = new AppUpdatePackage("BlueBox-1.3.0-win-x64-patch.zip", "https://github.com/rsh-cyber/BlueBox/releases/download/v1.3.0/BlueBox-1.3.0-win-x64-patch.zip", 1024, new string('a', 64)),
                SignatureAlgorithm = AppUpdateManifest.SupportedSignatureAlgorithm,
                Signature = ""
            }.Sign(privatePem);
            Check(appUpdate.VerifySignature(publicPem), "AppUpdateManifest signature sanity check failed.");
            Check(!(emptyCatalog with { Signature = appUpdate.Signature }).VerifySignature(publicPem),
                "AppUpdateManifest signature unexpectedly verified PluginCatalogManifest.");

            // Catalog signature cannot verify a PackageManifest either.
            var pkg = new PluginPackageManifest
            {
                SchemaVersion = 1,
                KeyId = PluginPackageManifest.DefaultKeyId,
                Id = "sample-ext",
                Name = "Sample",
                Summary = "Summary",
                Version = "1.0.0",
                MinAppVersion = "1.3.0",
                Category = PluginCategories.Codec,
                License = "MIT",
                RiskLevel = PluginRiskLevels.Standard,
                RiskWarnings = [],
                Capabilities = ["sample-cap"],
                Files = [new PluginFileEntry { Path = "readme.txt", Bytes = 4, Sha256 = new string('b', 64) }],
                SignatureAlgorithm = PluginPackageManifest.SupportedSignatureAlgorithm,
                Signature = emptyCatalog.Signature
            };
            Check(!pkg.VerifySignature(publicPem), "Catalog signature unexpectedly verified PluginPackageManifest.");

            // Unmapped JSON properties must be rejected.
            byte[] badJson = Encoding.UTF8.GetBytes("""{"schemaVersion":1,"keyId":"official-v1","publishedAtUtc":"2026-12-23T00:00:00Z","plugins":[],"signatureAlgorithm":"ECDSA-P256-SHA256","signature":"","extraField":true}""");
            ExpectThrows<JsonException>(() => PluginCatalogManifest.Parse(badJson), "Unknown field must be rejected.");
        });

        test("Plugins / UpdateInstallPathPolicy permanently protects tools/plugins and enforces 11-file CoEmu set", () =>
        {
            foreach (string path in new[]
            {
                "tools/plugins", "tools/plugins/foo/bar.dll", "tools/PLUGINS/foo/plugin.manifest.json",
                "TOOLS/Plugins/any.txt"
            })
            {
                ExpectThrows<InvalidDataException>(() => UpdateInstallPathPolicy.IsToolExcluded(path, directory: false, []),
                    "tools/plugins file must throw: " + path);
                ExpectThrows<InvalidDataException>(() => UpdateInstallPathPolicy.IsToolExcluded(path, directory: true, []),
                    "tools/plugins dir must throw: " + path);
                ExpectThrows<InvalidDataException>(() => UpdateInstallPathPolicy.ValidateDeletion(path, []),
                    "tools/plugins deletion must throw: " + path);
            }
            Check(!UpdateInstallPathPolicy.ManagedDirectories.Any(d => d.Contains("plugins", StringComparison.OrdinalIgnoreCase) || d.Contains("co-emu", StringComparison.OrdinalIgnoreCase)),
                "Neither tools/plugins nor tools/co-emu may appear in ManagedDirectories.");

            // CoEmu allowlist: exact 11 files allowed; fixtures/unknown/wrong case rejected; partial set rejected.
            Check(!UpdateInstallPathPolicy.IsToolExcluded("tools/co-emu", directory: true, []), "tools/co-emu dir node should be allowed.");
            Check(!UpdateInstallPathPolicy.IsToolExcluded("tools/co-emu/licenses", directory: true, []), "tools/co-emu/licenses dir node should be allowed.");
            foreach (string f in UpdateInstallPathPolicy.CoEmuFiles)
                Check(!UpdateInstallPathPolicy.IsToolExcluded(f, directory: false, []), "CoEmu file should be allowed: " + f);

            foreach (string bad in new[]
            {
                "tools/co-emu/fixtures/CoEmuFixture.x86.dll",
                "tools/co-emu/BlueBox.CoEmu.EXE",
                "tools/co-emu/licenses/EXTRA.txt",
                "tools/Co-Emu/source.json"
            })
            {
                ExpectThrows<InvalidDataException>(() => UpdateInstallPathPolicy.IsToolExcluded(bad, directory: false, []),
                    "Invalid CoEmu path must throw: " + bad);
            }

            UpdateInstallPathPolicy.ValidateEmuSet(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            UpdateInstallPathPolicy.ValidateEmuSet(new HashSet<string>(UpdateInstallPathPolicy.CoEmuFiles, StringComparer.OrdinalIgnoreCase));
            ExpectThrows<InvalidDataException>(() =>
                UpdateInstallPathPolicy.ValidateEmuSet(new HashSet<string>(UpdateInstallPathPolicy.CoEmuFiles.Take(2), StringComparer.OrdinalIgnoreCase)),
                "Partial CoEmu set must be rejected.");
        });

        test("Plugins / offline signed ZIP install, integrity verify, toggle, upgrade, rollback recovery, and uninstall", () =>
        {
            string work = MakeDir("lifecycle");
            string installRoot = Path.Combine(work, "app");
            Directory.CreateDirectory(installRoot);
            var store = new UserSettingsStore(UserSettingsStore.GetDefaultPath(installRoot));

            string zipV1 = CreateSignedPluginZip(
                Path.Combine(work, "demo-1.0.0.zip"), "demo-codec", "1.0.0", PluginRiskLevels.Standard,
                new() { ["readme.txt"] = "hello v1"u8.ToArray(), ["sub/data.bin"] = [1, 2, 3, 4] });

            var installed1 = PluginInstaller.InstallFromArchive(installRoot, zipV1, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            Check(installed1.Manifest.Id == "demo-codec" && installed1.Enabled && !installed1.ReplacedExisting, "v1 install mismatch.");

            var summaries = PluginInstaller.ReadCapabilitySummaries(installRoot, store.Read(), publicPem, "1.2.2-snapshot");
            Check(summaries.Length == 1 && summaries[0].Id == "demo-codec" && summaries[0].Version == "1.0.0" && summaries[0].Enabled,
                "Capability summary missing verified plugin.");

            // Disable -> reflected in settings & capabilities.
            PluginInstaller.SetPluginEnabled(installRoot, "demo-codec", false, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            summaries = PluginInstaller.ReadCapabilitySummaries(installRoot, store.Read(), publicPem, "1.2.2-snapshot");
            Check(summaries.Length == 1 && !summaries[0].Enabled, "Disable preference did not persist.");

            // Upgrade to v1.1.0 -> replaces cleanly.
            string zipV2 = CreateSignedPluginZip(
                Path.Combine(work, "demo-1.1.0.zip"), "demo-codec", "1.1.0", PluginRiskLevels.Standard,
                new() { ["readme.txt"] = "hello v2"u8.ToArray() });
            var installed2 = PluginInstaller.InstallFromArchive(installRoot, zipV2, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            Check(installed2.ReplacedExisting && installed2.Manifest.Version == "1.1.0", "Upgrade did not replace existing plugin.");
            Check(!File.Exists(Path.Combine(installRoot, "tools/plugins/demo-codec/sub/data.bin")), "Stale v1 file survived upgrade.");

            // Tampering an installed file fails local integrity verification & hides it from verified capabilities.
            File.WriteAllText(Path.Combine(installRoot, "tools/plugins/demo-codec/readme.txt"), "tampered!");
            var listAfterTamper = PluginInstaller.ListInstalled(installRoot, store.Read(), publicPem, "1.2.2-snapshot");
            Check(listAfterTamper.Count == 1 && !listAfterTamper[0].IntegrityVerified && !listAfterTamper[0].Enabled &&
                listAfterTamper[0].State == PluginStates.Failed && listAfterTamper[0].ReasonCode == PluginReasonCodes.IntegrityFailed,
                "Tampered plugin was not flagged as integrity failure.");
            Check(PluginInstaller.ReadCapabilitySummaries(installRoot, store.Read(), publicPem, "1.2.2-snapshot").Length == 0,
                "Tampered plugin must be excluded from verified capabilities.");

            // Uninstall cleans directory and settings preference.
            PluginInstaller.Uninstall(installRoot, "demo-codec", store);
            Check(!Directory.Exists(Path.Combine(installRoot, "tools/plugins/demo-codec")), "Plugin dir not deleted on uninstall.");
            Check(store.Read().Plugins is null or { Count: 0 }, "Plugin preference not removed on uninstall.");
        });

        test("Plugins / rejects tampered ZIP, extra unsigned file, symlink, path traversal, incompatible version, and unconsented high-risk DLC", () =>
        {
            string work = MakeDir("security");
            string installRoot = Path.Combine(work, "app");
            Directory.CreateDirectory(installRoot);
            var store = new UserSettingsStore(UserSettingsStore.GetDefaultPath(installRoot));

            string tampered = CreateSignedPluginZip(Path.Combine(work, "tampered.zip"), "bad-a", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.bin"] = [9, 8, 7] }, tamperFileAfterManifest: true);
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, tampered, store, publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Tampered file must fail SHA-256 check.");

            string extra = CreateSignedPluginZip(Path.Combine(work, "extra.zip"), "bad-b", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.bin"] = [1, 2] }, addExtraUnsignedFile: true);
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, extra, store, publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Extra unsigned file in ZIP must fail.");

            string symlink = CreateSignedPluginZip(Path.Combine(work, "symlink.zip"), "bad-c", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.bin"] = [1, 2] }, addSymlinkEntry: true);
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, symlink, store, publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Symlink entry in ZIP must fail.");

            string traversal = CreateSignedPluginZip(Path.Combine(work, "traversal.zip"), "bad-d", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.bin"] = [1, 2] }, badRelativePath: "../escape.bin");
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, traversal, store, publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Path traversal in ZIP must fail.");

            string incompatible = CreateSignedPluginZip(Path.Combine(work, "incompat.zip"), "bad-e", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.bin"] = [1, 2] }, minAppVersion: "2.0.0");
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, incompatible, store, publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Incompatible minAppVersion must fail.");

            // High-risk experimental DLC requires explicit acceptedRiskVersion == version.
            string highRisk = CreateSignedPluginZip(Path.Combine(work, "exp-dlc.zip"), "exp-capture", "1.0.0",
                PluginRiskLevels.Experimental, new() { ["info.txt"] = "experimental"u8.ToArray() });
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, highRisk, store, acceptedRiskVersion: null, publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Experimental DLC without acceptedRiskVersion must fail.");
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, highRisk, store, acceptedRiskVersion: "0.9.0", publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Experimental DLC with wrong acceptedRiskVersion must fail.");

            var okExp = PluginInstaller.InstallFromArchive(installRoot, highRisk, store, acceptedRiskVersion: "1.0.0", publicKeyPem: publicPem, currentAppVersion: "1.3.0");
            Check(okExp.Manifest.Id == "exp-capture" && okExp.Enabled, "Experimental DLC with matching acceptedRiskVersion should install.");

            // Reserved IDs must be rejected.
            foreach (string reserved in new[] { "co-emu", "co-trace", "co-worker", "llama", "ffmpeg", "plugins", "con" })
                Check(!PluginMetadataValidator.IsValidPluginId(reserved), "Reserved ID should be rejected: " + reserved);

            // Catalog entry vs inner package metadata mismatch must be rejected even when both are validly signed.
            string validZip = CreateSignedPluginZip(Path.Combine(work, "match-check.zip"), "match-id", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.bin"] = [1, 2, 3] });
            byte[] validZipBytes = File.ReadAllBytes(validZip);
            var mismatchedCatalog = new PluginCatalogEntry
            {
                Id = "match-id",
                Name = "Tampered Display Name",
                Summary = "Signed test extension",
                Version = "1.0.0",
                MinAppVersion = "1.3.0",
                Category = PluginCategories.Codec,
                License = "MIT",
                LicenseUrl = "https://example.com/license",
                SourceOfferUrl = "https://example.com/source",
                RiskLevel = PluginRiskLevels.Standard,
                RiskWarnings = [],
                Capabilities = ["test-cap-match-id"],
                Package = new PluginPackageDescriptor
                {
                    Url = "https://example.com/match-check.zip",
                    Bytes = validZipBytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(validZipBytes)).ToLowerInvariant()
                }
            };
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, validZip, store, expectedCatalog: mismatchedCatalog,
                    publicKeyPem: publicPem, currentAppVersion: "1.3.0"),
                "Mismatched catalog vs inner manifest metadata must fail.");
        });

        test("Plugins / CatalogClient distinguishes 404 NotPublished from SignatureInvalid and empty signed catalog", () =>
        {
            Check(PluginCatalogClient.DefaultCatalogUrl == "https://github.com/rsh-cyber/BlueBox-Plugins/releases/latest/download/plugins.json",
                "DefaultCatalogUrl must point to dedicated BlueBox-Plugins repository.");

            // 1. 404 from official source -> NotPublished (NOT an error, UI keeps showing 暂无插件).
            using var notFoundClient = new PluginCatalogClient(
                new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), publicPem);
            var res404 = notFoundClient.FetchCatalogAsync(preferDomesticMirror: false).GetAwaiter().GetResult();
            Check(res404.Status == PluginCatalogFetchStatus.NotPublished, "404 should map to NotPublished.");

            // 2. Signed empty catalog -> Available with 0 plugins.
            var emptySigned = new PluginCatalogManifest
            {
                SchemaVersion = 1,
                KeyId = PluginCatalogManifest.DefaultKeyId,
                PublishedAtUtc = "2026-12-23T00:00:00Z",
                Plugins = [],
                SignatureAlgorithm = PluginCatalogManifest.SupportedSignatureAlgorithm,
                Signature = ""
            }.Sign(privatePem);
            byte[] emptyBytes = JsonSerializer.SerializeToUtf8Bytes(emptySigned, DataJson.Options);
            using var okClient = new PluginCatalogClient(
                new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(emptyBytes) }), publicPem);
            var resOk = okClient.FetchCatalogAsync(preferDomesticMirror: false).GetAwaiter().GetResult();
            Check(resOk.Status == PluginCatalogFetchStatus.Available && resOk.Catalog is { Plugins.Count: 0 },
                "Empty signed catalog should return Available with 0 plugins.");

            // 3. Tampered signature -> SignatureInvalid (NEVER silently treated as empty!).
            var badSigned = emptySigned with { Signature = Convert.ToBase64String(new byte[64]) };
            byte[] badBytes = JsonSerializer.SerializeToUtf8Bytes(badSigned, DataJson.Options);
            using var badClient = new PluginCatalogClient(
                new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(badBytes) }), publicPem);
            var resBad = badClient.FetchCatalogAsync(preferDomesticMirror: false).GetAwaiter().GetResult();
            Check(resBad.Status == PluginCatalogFetchStatus.SignatureInvalid,
                "Invalid signature must return SignatureInvalid.");
        });

        test("Plugins / crash recovery restores backed-up plugin if process died mid-swap", () =>
        {
            string work = MakeDir("recovery");
            string installRoot = Path.Combine(work, "app");
            string backupDir = Path.Combine(installRoot, "Data/plugins/backup/demo-tx1");
            string targetDir = Path.Combine(installRoot, "tools/plugins/demo");
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(Path.Combine(installRoot, "tools/plugins"));
            File.WriteAllText(Path.Combine(backupDir, "keep.txt"), "restored");
            string txJson = JsonSerializer.Serialize(new
            {
                transactionId = "tx1",
                pluginId = "demo",
                operation = "install",
                stageDir = (string?)null,
                backupDir,
                targetDir
            });
            File.WriteAllText(Path.Combine(installRoot, "Data/plugins/transaction.json"), txJson);

            PluginInstaller.RecoverPendingTransaction(installRoot);
            Check(File.Exists(Path.Combine(targetDir, "keep.txt")), "Backup was not restored on crash recovery.");
            Check(!File.Exists(Path.Combine(installRoot, "Data/plugins/transaction.json")), "Transaction file not cleared.");
        });

        test("Plugins / desktop Settings tab shows 暂无插件 empty state by default without auto-networking", () =>
        {
            string work = MakeDir("desktop-ui");
            string settingsPath = Path.Combine(work, "Data", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            var window = new MainWindow(false, settingsPath);
            try
            {
                window.Show();
                Check(window.NavPlugins.Content?.ToString()?.Contains("插件市场") == true, "NavPlugins label mismatch.");
                window.NavSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.NavPlugins.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.PluginMarketplaceView.Visibility == Visibility.Visible, "PluginMarketplaceView not shown.");
                Check(window.PluginMarketplaceView.PluginEmptyCard.Visibility == Visibility.Visible &&
                    window.PluginMarketplaceView.PluginEmptyTitle.Text == "暂无插件",
                    "Empty state card should display 暂无插件.");
                Check(window.PluginMarketplaceView.PluginCardsPanel.Children.Count == 0,
                    "No placeholder cards should be shown in empty state.");
            }
            finally { window.Close(); }
        });

        test("Plugins / P1-2 download cancellation cleans up temporary .download-*.zip", () =>
        {
            string work = MakeDir("cancel-dl");
            byte[] chunk = new byte[64 * 1024];
            var entry = new PluginCatalogEntry
            {
                Id = "cancel-ext", Name = "Cancel Test", Summary = "Test", Version = "1.0.0",
                MinAppVersion = "1.2.2-snapshot", Category = PluginCategories.Codec, License = "MIT",
                RiskLevel = PluginRiskLevels.Standard, RiskWarnings = [], Capabilities = ["cap-a"],
                Package = new PluginPackageDescriptor
                {
                    Url = "https://example.com/cancel.zip",
                    Bytes = chunk.Length,
                    Sha256 = new string('a', 64)
                }
            };
            using var cts = new CancellationTokenSource();
            var content = new StreamContent(new CancelMidwayStream(chunk.Length, cts));
            content.Headers.ContentLength = chunk.Length;
            var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            using var client = new PluginCatalogClient(handler, publicPem);
            ExpectThrows<OperationCanceledException>(() =>
                client.DownloadPackageAsync(entry, work, preferDomesticMirror: false, cancellationToken: cts.Token).GetAwaiter().GetResult(),
                "Canceled download should throw OperationCanceledException.");
            Check(Directory.GetFiles(work, ".download-*.zip").Length == 0,
                "Canceled download left behind temporary .download-*.zip file.");
        });

        test("Plugins / P1-3 recovery rejects out-of-root backupDir and preserves transaction.json on failure", () =>
        {
            string work = MakeDir("recover-guard");
            string installRoot = Path.Combine(work, "app");
            string outsideDir = Path.Combine(work, "outside");
            Directory.CreateDirectory(Path.Combine(installRoot, "Data/plugins"));
            Directory.CreateDirectory(outsideDir);
            string txPath = Path.Combine(installRoot, "Data/plugins/transaction.json");
            File.WriteAllText(txPath, JsonSerializer.Serialize(new
            {
                transactionId = "tx-bad",
                pluginId = "demo",
                operation = "install",
                stageDir = (string?)null,
                backupDir = outsideDir,
                targetDir = Path.Combine(installRoot, "tools/plugins/demo")
            }));

            ExpectThrows<InvalidDataException>(() => PluginInstaller.RecoverPendingTransaction(installRoot),
                "Out-of-root backupDir must be rejected.");
            Check(File.Exists(txPath), "transaction.json must NOT be deleted when recovery fails.");
        });

        test("Plugins / P2-3 ReadCapabilitySummaries degrades safely when settings.json is corrupt", () =>
        {
            string work = MakeDir("corrupt-settings");
            string installRoot = Path.Combine(work, "app");
            Directory.CreateDirectory(Path.Combine(installRoot, "Data"));
            File.WriteAllText(Path.Combine(installRoot, "Data/settings.json"), "{ invalid json");
            var summaries = PluginInstaller.ReadCapabilitySummaries(installRoot, publicPem);
            Check(summaries.Length == 0, "Corrupt settings.json should degrade to empty capabilities without throwing.");
        });

        test("Plugins / P1-1 desktop PluginMarketplacePanel reads fresh settings immediately after install/toggle", () =>
        {
            string work = MakeDir("ui-fresh");
            string installRoot = Path.Combine(work, "app");
            Directory.CreateDirectory(Path.Combine(installRoot, "Data"));
            string settingsPath = Path.Combine(installRoot, "Data/settings.json");
            var store = new UserSettingsStore(settingsPath);
            string zip = CreateSignedPluginZip(Path.Combine(work, "ui-demo.zip"), "ui-demo", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.txt"] = "ok"u8.ToArray() }, minAppVersion: "1.0.0");

            PluginInstaller.InstallFromArchive(installRoot, zip, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            Check(store.Read().Plugins?["ui-demo"].Enabled == true, "Installed plugin should be enabled in fresh store.");

            PluginInstaller.SetPluginEnabled(installRoot, "ui-demo", false, store, publicKeyPem: publicPem);
            Check(store.Read().Plugins?["ui-demo"].Enabled == false, "Disabled plugin should immediately reflect false in fresh store.");

            // Verify PluginMarketplacePanel.Bind + RefreshView displays non-official-key plugin with 第三方 badge,
            // and hides 第三方 badge when verified with the matching official key.
            static IEnumerable<string> CollectCardTexts(DependencyObject rootObj)
            {
                if (rootObj is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) yield return tb.Text;
                int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(rootObj);
                if (count > 0)
                {
                    for (int i = 0; i < count; i++)
                        foreach (string s in CollectCardTexts(System.Windows.Media.VisualTreeHelper.GetChild(rootObj, i)))
                            yield return s;
                }
                else
                {
                    foreach (object child in LogicalTreeHelper.GetChildren(rootObj))
                    {
                        if (child is DependencyObject dep)
                            foreach (string s in CollectCardTexts(dep))
                                yield return s;
                    }
                }
            }

            var panel = new PluginMarketplacePanel();
            panel.Bind(installRoot, store);
            Check(panel.PluginCardsPanel.Children.Count == 1,
                "Non-official-key local plugin should appear in PluginMarketplacePanel as third-party.");
            string[] thirdPartyTexts = CollectCardTexts(panel.PluginCardsPanel.Children[0]).ToArray();
            Check(thirdPartyTexts.Contains("第三方"), "Third-party plugin card must display 第三方 badge.");

            var officialPanel = new PluginMarketplacePanel { PublicKeyPemOverride = publicPem };
            officialPanel.Bind(installRoot, store);
            Check(officialPanel.PluginCardsPanel.Children.Count == 1,
                "Official-key local plugin should appear in PluginMarketplacePanel.");
            string[] officialTexts = CollectCardTexts(officialPanel.PluginCardsPanel.Children[0]).ToArray();
            Check(!officialTexts.Contains("第三方") && !officialTexts.Contains("官方"),
                "Official plugin card should not display 第三方 or redundant 官方 badge.");
        });

        test("Plugins / local unsigned third-party ZIP (including single-folder layout) installs as third-party while online catalog still requires official signature", () =>
        {
            string work = MakeDir("third-party");
            string installRoot = Path.Combine(work, "app");
            Directory.CreateDirectory(installRoot);
            var store = new UserSettingsStore(UserSettingsStore.GetDefaultPath(installRoot));

            // 1. Minimal unsigned third-party ZIP wrapped in a single top-level directory (like right-click compress folder).
            string zipPath = Path.Combine(work, "community-tool.zip");
            using (var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                var mf = zip.CreateEntry("my-plugin-folder/plugin.manifest.json");
                using (var s = mf.Open())
                    s.Write("""{"id":"community-ext","name":"社区自制插件","author":"某位大佬","version":"0.2.0"}"""u8);
                var payload = zip.CreateEntry("my-plugin-folder/scripts/helper.txt");
                using (var s = payload.Open())
                    s.Write("hello community"u8);
            }

            var inspected = PluginInstaller.InspectArchive(zipPath, publicPem);
            Check(!inspected.IsOfficial && inspected.Manifest.Id == "community-ext" && inspected.Manifest.Author == "某位大佬",
                "Unsigned local ZIP should inspect cleanly as third-party.");

            var installed = PluginInstaller.InstallFromArchive(installRoot, zipPath, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            Check(!installed.IsOfficial && installed.Enabled, "Third-party plugin should install and enable cleanly.");
            Check(File.Exists(Path.Combine(installRoot, "tools/plugins/community-ext/scripts/helper.txt")),
                "Single-folder ZIP wrapper prefix should be stripped on install.");

            var listed = PluginInstaller.ListInstalled(installRoot, store.Read(), publicPem);
            Check(listed.Count == 1 && !listed[0].IsOfficial && listed[0].IntegrityVerified && listed[0].Enabled,
                "Listed third-party plugin state mismatch.");
            var summaries = PluginInstaller.ReadCapabilitySummaries(installRoot, store.Read(), publicPem);
            Check(summaries.Length == 1 && summaries[0].Source == "third-party",
                "Capability summary must report Source = third-party.");

            // 2. Online catalog install (expectedCatalog != null) STILL strictly rejects unsigned/non-official ZIPs.
            string flatUnsigned = Path.Combine(work, "flat-unsigned.zip");
            byte[] data = "abc"u8.ToArray();
            string unsignedZip = CreateSignedPluginZip(flatUnsigned, "spoof-official", "1.0.0",
                PluginRiskLevels.Standard, new() { ["a.bin"] = data }, minAppVersion: "1.0.0", overrideSignature: "");
            byte[] unsignedZipBytes = File.ReadAllBytes(unsignedZip);
            var catalogEntry = new PluginCatalogEntry
            {
                Id = "spoof-official",
                Name = "Test Plugin spoof-official",
                Summary = "Signed test extension",
                Version = "1.0.0",
                MinAppVersion = "1.0.0",
                Category = PluginCategories.Codec,
                License = "MIT",
                LicenseUrl = "https://example.com/license",
                SourceOfferUrl = "https://example.com/source",
                RiskLevel = PluginRiskLevels.Standard,
                RiskWarnings = [],
                Capabilities = ["test-cap-spoof-official"],
                Package = new PluginPackageDescriptor
                {
                    Url = "https://example.com/spoof.zip",
                    Bytes = unsignedZipBytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(unsignedZipBytes)).ToLowerInvariant()
                }
            };
            ExpectThrows<InvalidDataException>(() =>
                PluginInstaller.InstallFromArchive(installRoot, unsignedZip, store, expectedCatalog: catalogEntry,
                    publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot"),
                "Online catalog install must still reject unsigned package.");
        });

        test("Plugins / Sakura-style broken directory inventory surfaces missing/invalid manifests with diagnostics and uninstalls cleanly", () =>
        {
            string work = MakeDir("broken-inventory");
            string installRoot = Path.Combine(work, "app");
            string pluginsRoot = Path.Combine(installRoot, "tools/plugins");
            Directory.CreateDirectory(Path.Combine(pluginsRoot, "missing-mf"));
            Directory.CreateDirectory(Path.Combine(pluginsRoot, "bad-json"));
            File.WriteAllText(Path.Combine(pluginsRoot, "bad-json/plugin.manifest.json"), "{ not valid json");
            var store = new UserSettingsStore(UserSettingsStore.GetDefaultPath(installRoot));

            var listed = PluginInstaller.ListInstalled(installRoot, store.Read(), publicPem, "1.2.2-snapshot");
            Check(listed.Count == 2, "Broken plugin directories must stay visible instead of being silently hidden.");

            var missing = listed.Single(p => p.DirectoryName == "missing-mf");
            Check(missing.State == PluginStates.Failed && missing.ReasonCode == PluginReasonCodes.ManifestMissing && missing.Diagnostic is not null,
                "Missing manifest directory should report PLUGIN_MANIFEST_MISSING.");

            var invalid = listed.Single(p => p.DirectoryName == "bad-json");
            Check(invalid.State == PluginStates.Failed && invalid.ReasonCode == PluginReasonCodes.ManifestInvalid && invalid.Diagnostic is not null,
                "Malformed manifest directory should report PLUGIN_MANIFEST_INVALID.");

            // Both broken directories can be cleanly uninstalled by directoryName.
            PluginInstaller.Uninstall(installRoot, missing.Manifest.Id, store, missing.DirectoryName);
            PluginInstaller.Uninstall(installRoot, invalid.Manifest.Id, store, invalid.DirectoryName);
            Check(PluginInstaller.ListInstalled(installRoot, store.Read(), publicPem, "1.2.2-snapshot").Count == 0,
                "Broken plugin directories should be cleanly removable.");
        });

        test("Plugins / enable-time dry-run probe runs entry, rolls back with sanitized Sakura diagnostics on failure/timeout, and recovers on retry", () =>
        {
            string work = MakeDir("enable-probe");
            string installRoot = Path.Combine(work, "app");
            Directory.CreateDirectory(installRoot);
            var store = new UserSettingsStore(UserSettingsStore.GetDefaultPath(installRoot));

            // 1. Failing probe plugin: writes secret + error to stderr, exits with code 42.
            string failZip = Path.Combine(work, "probe-fail.zip");
            using (var fs = new FileStream(failZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                var mf = zip.CreateEntry("plugin.manifest.json");
                using (var s = mf.Open())
                    s.Write("""{"id":"probe-fail","name":"试跑失败插件","version":"0.1.0","entry":"check.cmd","probeArgs":["--check"]}"""u8);
                var cmd = zip.CreateEntry("check.cmd");
                using (var s = cmd.Open())
                    s.Write("@echo off\r\necho missing dependency api_key=supersecret999 1>&2\r\nexit /b 42\r\n"u8);
            }

            var res = PluginInstaller.InstallFromArchive(installRoot, failZip, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            Check(!res.Enabled && res.ProbeResult is { Success: false, ReasonCode: PluginReasonCodes.ProbeFailed },
                "Failing probe must leave plugin disabled and report PLUGIN_PROBE_FAILED.");
            var diag = res.ProbeResult!.Diagnostic;
            Check(diag is not null && diag.ExitCode == 42 && diag.Stage == "plugin.probe",
                "Failure diagnostic must record exitCode=42 and stage=plugin.probe.");
            Check(diag!.Diagnostic.Contains("missing dependency") && !diag.Diagnostic.Contains("supersecret999") && diag.Diagnostic.Contains("[REDACTED]"),
                "Diagnostic must preserve stderr text while redacting credentials.");

            // Failure persists in inventory & renders Sakura-style error UI with 重试启用 + 复制报错详情.
            var listedFail = PluginInstaller.ListInstalled(installRoot, store.Read(), publicPem, "1.2.2-snapshot");
            Check(listedFail.Count == 1 && listedFail[0].State == PluginStates.Failed && listedFail[0].ReasonCode == PluginReasonCodes.ProbeFailed,
                "Failed probe state must persist in ListInstalled.");

            static IEnumerable<string> CollectAllTexts(DependencyObject rootObj)
            {
                if (rootObj is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) yield return tb.Text;
                if (rootObj is ContentControl cc && cc.Content is string cs && !string.IsNullOrEmpty(cs)) yield return cs;
                if (rootObj is HeaderedContentControl hcc && hcc.Header is string hs && !string.IsNullOrEmpty(hs)) yield return hs;
                foreach (object child in LogicalTreeHelper.GetChildren(rootObj))
                {
                    if (child is DependencyObject dep)
                        foreach (string s in CollectAllTexts(dep))
                            yield return s;
                }
            }
            var panel = new PluginMarketplacePanel { PublicKeyPemOverride = publicPem };
            panel.Bind(installRoot, store);
            string[] cardTexts = CollectAllTexts(panel.PluginCardsPanel.Children[0]).ToArray();
            Check(cardTexts.Contains("启动失败") && cardTexts.Contains("复制报错详情") && cardTexts.Contains("重试启用") &&
                cardTexts.Any(t => t.Contains("PLUGIN_PROBE_FAILED")),
                "Failed plugin card must display 启动失败, PLUGIN_PROBE_FAILED, 复制报错详情, and 重试启用.");

            // 2. Fix entry script -> retry enable -> probe passes and clears failure diagnostic!
            File.WriteAllText(Path.Combine(installRoot, "tools/plugins/probe-fail/check.cmd"), "@echo off\r\necho probe ok\r\nexit /b 0\r\n");
            var retry = PluginInstaller.SetPluginEnabled(installRoot, "probe-fail", true, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            Check(retry.Success && retry.ReasonCode == PluginReasonCodes.Ready, "Retry enable after fixing entry should pass probe.");
            var listedOk = PluginInstaller.ListInstalled(installRoot, store.Read(), publicPem, "1.2.2-snapshot");
            Check(listedOk.Count == 1 && listedOk[0].Enabled && listedOk[0].State == PluginStates.Active && listedOk[0].Diagnostic is null,
                "Successful retry must mark plugin active and clear LastDiagnostic.");

            // 3. Timeout probe -> killed cleanly and reports PLUGIN_PROBE_TIMEOUT.
            string timeoutZip = Path.Combine(work, "probe-timeout.zip");
            using (var fs = new FileStream(timeoutZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                var mf = zip.CreateEntry("plugin.manifest.json");
                using (var s = mf.Open())
                    s.Write("""{"id":"probe-timeout","name":"超时测试插件","version":"0.1.0","entry":"hang.cmd","probeTimeoutMs":600}"""u8);
                var cmd = zip.CreateEntry("hang.cmd");
                using (var s = cmd.Open())
                    s.Write("@echo off\r\nping -n 10 127.0.0.1 >nul\r\nexit /b 0\r\n"u8);
            }
            var timeoutRes = PluginInstaller.InstallFromArchive(installRoot, timeoutZip, store, publicKeyPem: publicPem, currentAppVersion: "1.2.2-snapshot");
            Check(!timeoutRes.Enabled && timeoutRes.ProbeResult is { Success: false, ReasonCode: PluginReasonCodes.ProbeTimeout },
                "Hanging probe must time out cleanly with PLUGIN_PROBE_TIMEOUT.");
        });
    }
}
