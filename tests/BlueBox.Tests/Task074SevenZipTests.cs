using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task074SevenZipTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task074-7z")).FullName;
        foreach (string method in new[] { "Deflate", "LZMA", "LZMA2", "BCJ", "BCJ-LZMA", "BCJ2" })
        {
            test("TASK-074 7z independently compressed solid " + method + " members and empty file", () =>
            {
                string path = Save(work, method + ".7z", Fixture(method));
                var rows = Read(path);
                Check(rows.Select(row => row.Name).SequenceEqual(["empty.dat", "plain.txt", "sub/branches.bin"]),
                    "7z directory and substream mapping changed.");
                Check(Bytes(rows[0]).Length == 0, "7z empty file changed.");
                Check(Hash(rows[1]) == "83797451A2D820F0157752326607272A2965499F3D2CF4E66792EB949C2A9E5A", "7z text SHA-256 changed.");
                Check(Hash(rows[2]) == "3DD6791CE03E158E5071946B118078E1E72B21D13395889C99DCC10F0217CA82", "7z branch data SHA-256 changed.");
            });
        }

        test("TASK-074 7z reads Windows bsdtar archives created with relative root names", () =>
        {
            string path = Save(work, "bsdtar.7z", Fixture("BsdTarDot"));
            var rows = Read(path);
            var branch = rows.Single(row => row.Name == "sub/branches.bin");
            Check(rows.Length == 3 && branch.OriginalName == "./sub/branches.bin" &&
                Hash(branch) == "3DD6791CE03E158E5071946B118078E1E72B21D13395889C99DCC10F0217CA82",
                "7z relative root handling changed a Windows bsdtar member path or payload.");
        });

        test("TASK-074 7z carries the LZMA2 dictionary and probability models across chunks", () =>
        {
            string path = Save(work, "multi.7z", Fixture("LZMA2Multi"));
            var row = Read(path).Single();
            Check(row.Name == "large.bin" &&
                Hash(row) == "C3B09703B16A8854AA3F0F4929C82A918DD30B1D929FF3F04024262646F4D477",
                "LZMA2 lost history or probability state across chunk boundaries.");
        });

        test("TASK-074 7z verifies start and next header CRCs and truncated directories", () =>
        {
            byte[] fixture = CopyArchive("original.bin", "known bytes"u8.ToArray());
            string path = Save(work, "copy.7z", fixture);
            Check(Bytes(Read(path).Single()).SequenceEqual("known bytes"u8.ToArray()), "7z Copy did not preserve bytes.");
            var broken = fixture.ToArray();
            broken[8] ^= 1;
            Refuse(Save(work, "bad-start.7z", broken), "Start Header CRC");
            broken = fixture.ToArray();
            broken[^1] ^= 1;
            Refuse(Save(work, "bad-next.7z", broken), "Next Header CRC");
            Refuse(Save(work, "short.7z", fixture[..^1]), "截断");
        });

        test("TASK-074 7z distinguishes pack, folder and member CRC failures", () =>
        {
            foreach (string target in new[] { "Pack", "Folder", "成员" })
            {
                byte[] fixture = CopyArchive("original.bin", "known bytes"u8.ToArray(), brokenCrc: target);
                string path = Save(work, "bad-" + target + ".7z", fixture);
                var rejected = new List<string>();
                Check(Read(path, rejected).Length == 0 && rejected.Single().Contains(target + " CRC", StringComparison.Ordinal),
                    "7z corrupt " + target + " data escaped verification or lost its diagnostic.");
            }
        });

        test("TASK-074 7z validates the actual Deflate and LZMA2 packed stream endings", () =>
        {
            byte[] plain = "seven zip short payload\n"u8.ToArray();
            using var buffer = new MemoryStream();
            using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(plain);

            byte[] deflated = buffer.ToArray();
            byte[] lzma2Raw = [1, 0, (byte)(plain.Length - 1), .. plain, 2, 0, 0, 0x21, 0];
            byte[] lzma2Plain = [.. plain, 0x21];
            foreach (var (name, unpacked, packed, method) in new[]
            {
                ("deflate", plain, deflated, new byte[] { 3, 4, 1, 8 }),
                ("lzma2", lzma2Plain, lzma2Raw, new byte[] { 0x21, 0x21, 1, 0 })
            })
            {
                string path = Save(work, name + "-packed.7z", CopyArchive("text.txt", unpacked, packed: packed, coder: method));
                Check(Bytes(Read(path).Single()).SequenceEqual(unpacked), name + " unpacked stream changed.");
                foreach (byte[] broken in new byte[][] { packed[..^1], [.. packed, 0] })
                {
                    var rejected = new List<string>();
                    path = Save(work, name + "-packed.7z", CopyArchive("text.txt", unpacked, packed: broken, coder: method));
                    Check(Read(path, rejected).Length == 0 && rejected.Count == 1,
                        name + " accepted truncated or trailing input despite valid outer CRCs.");
                }
            }
        });

        test("TASK-074 7z puts unsafe names and oversized output in the rejection report", () =>
        {
            var rejected = new List<string>();
            Check(Read(Save(work, "bad-path.7z", CopyArchive("./../escape.bin", "data"u8.ToArray())), rejected).Length == 0 &&
                rejected.Single().Contains("路径", StringComparison.Ordinal), "7z accepted a path outside the selected project.");
            rejected.Clear();
            Check(Read(Save(work, "too-large.7z", CopyArchive("oversized.bin", [0], expanded: 128 * 1024 * 1024 + 1)), rejected).Length == 0 &&
                rejected.Single().Contains("预算", StringComparison.Ordinal), "7z accepted an oversized output.");
        });

        test("TASK-074 7z checks solid member CRCs without discarding valid siblings", () =>
        {
            byte[] clean = Fixture("PlainDeflate");
            int split = 32 + (int)BinaryPrimitives.ReadUInt64LittleEndian(clean.AsSpan(12));
            byte[] header = clean[split..];
            int crcPosition = header.AsSpan().IndexOf(new byte[] { 0xE0, 0xCA, 0x82, 0x01 });
            Check(crcPosition >= 0, "Fixture member CRC was not located.");
            header[crcPosition] ^= 1;
            byte[] corrupt = WithHeader(clean[32..split], header);
            var rejected = new List<string>();
            var rows = Read(Save(work, "solid-crc.7z", corrupt), rejected);
            Check(rows.Select(row => row.Name).SequenceEqual(["empty.dat", "sub/branches.bin"]) &&
                Hash(rows[1]) == "3DD6791CE03E158E5071946B118078E1E72B21D13395889C99DCC10F0217CA82" &&
                rejected.Single().Contains("成员 CRC", StringComparison.Ordinal),
                "7z should preserve verified siblings of a corrupt solid member.");
        });

        test("TASK-074 7z scanner retains precise restrictions and counts readable members", () =>
        {
            string area = Directory.CreateDirectory(Path.Combine(work, "scan")).FullName;
            string magic = Save(area, "renamed.asset", Fixture("LZMA2"));
            var scan = CatalogScan(magic);
            Check(scan.Findings.Any(finding => finding.ReaderKey == "7Z" && finding.NativeReadable && finding.Entries == 3) &&
                scan.Report.ReaderTrials.Any(trial => trial.Detail.Contains("7z 编码目录", StringComparison.Ordinal)),
                "7z signature and encoded directory did not reach the shared catalog.");
            string mixed = Save(area, "mixed.7z", Fixture("LockedMembers"));
            scan = CatalogScan(mixed);
            Check(scan.Findings.Any(finding => finding.ReaderKey == "7Z" && finding.NativeReadable && finding.Entries == 3) &&
                scan.Report.ReaderTrials.Any(trial => trial.Detail.Contains("加密成员", StringComparison.Ordinal) && trial.Detail.Contains("1/3", StringComparison.Ordinal)),
                "7z scan did not retain both valid and locked entries.");
            string locked = Save(area, "all-locked.7z", Fixture("LockedOnly"));
            string firstVolume = Save(area, "volume.7z.001", Fixture("Split"));
            string continuation = Save(area, "volume.7z.002", "continuation"u8.ToArray());
            string orphan = Save(area, "unrelated.7z.003", "independent unrelated bytes"u8.ToArray());
            foreach (var (path, reason) in new[] { (locked, "加密成员"), (firstVolume, "分卷"), (continuation, "分卷") })
            {
                scan = CatalogScan(path);
                Check(scan.Findings.Any(finding => finding.ReaderKey == "7Z" && !finding.NativeReadable) &&
                    scan.Report.ReaderTrials.Any(trial => trial.Reason == "unsupported" &&
                        trial.Detail.Contains(reason, StringComparison.Ordinal)),
                    "7z scan marked a restricted archive readable or lost its restriction.");
            }
            Check(!CatalogScan(orphan).Findings.Any(finding => finding.ReaderKey == "7Z"),
                "An unverified volume extension was identified as 7z.");
        });

        test("TASK-074 7z identifies locked headers, locked members, unsupported coders and split volumes", () =>
        {
            Refuse(Save(work, "locked-header.7z", Fixture("LockedHeader")), "加密目录");
            foreach (var (source, reason) in new[] { ("LockedMembers", "加密"), ("PPMd", "03:04:01") })
            {
                var rejected = new List<string>();
                var rows = Read(Save(work, source + ".7z", Fixture(source)), rejected);
                Check(rows.Select(row => row.Name).SequenceEqual(["empty.dat"]) &&
                    rejected.Count == 2 && rejected.All(entry => entry.Contains(reason, StringComparison.Ordinal)),
                    "7z unsupported member diagnostics lost valid entries or the codec reason.");
            }
            Refuse(Save(work, "split.7z.001", Fixture("Split")), "分卷");
        });
    }

    private static ScanInventory CatalogScan(string path)
    {
        var scan = new ScanInventory(Path.GetDirectoryName(path)!, CancellationToken.None);
        scan.Collect(null);
        var file = scan.Files.Single(item => item.Path == path);
        byte[] head = scan.Read(file, 0, (int)Math.Min(file.Length, 4096));
        CatalogArchives.Inspect(scan, file, head);
        return scan;
    }

    private static ResourceSlice[] Read(string path, List<string>? errors = null) =>
        CatalogArchives.Read(path, "7Z", CancellationToken.None,
            errors == null ? null : (_, _, reason) => errors.Add(reason), Path.GetDirectoryName(path)!, null).ToArray();

    private static void Refuse(string path, string reason)
    {
        try { Read(path); }
        catch (Exception failure) when (failure is InvalidDataException or IOException or NotSupportedException)
        {
            Check(failure.Message.Contains(reason, StringComparison.Ordinal), "7z refusal missed " + reason + ": " + failure.Message);
            return;
        }
        throw new InvalidOperationException("7z accepted invalid archive " + Path.GetFileName(path));
    }

    private static string Hash(ResourceSlice row) => Convert.ToHexString(SHA256.HashData(Bytes(row)));

    private static byte[] Bytes(ResourceSlice slice)
    {
        if (slice.Decoded is { } bytes) return bytes;
        using var stream = slice.OpenPayload?.Invoke() ?? File.OpenRead(slice.Source);
        if (slice.OpenPayload == null) stream.Position = slice.Offset;
        var result = new byte[checked((int)slice.Length)];
        stream.ReadExactly(result);
        return result;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Save(string root, string name, byte[] bytes)
    {
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] CopyArchive(string name, byte[] payload, string? brokenCrc = null, int? expanded = null,
        byte[]? packed = null, byte[]? coder = null)
    {
        packed ??= payload;
        coder ??= [1, 0];
        using var directory = new MemoryStream();
        using var w = new BinaryWriter(directory);
        uint crc = Crc(payload);
        uint packedCrc = Crc(packed);
        w.Write(new byte[] { 1, 4, 6, 0, 1, 9 });
        Number(w, (ulong)packed.Length);
        w.Write(new byte[] { 10, 1 });
        w.Write(brokenCrc == "Pack" ? packedCrc ^ 1 : packedCrc);
        w.Write(new byte[] { 0, 7, 11, 1, 0, 1 });
        w.Write(coder);
        w.Write((byte)12);
        Number(w, (ulong)(expanded ?? payload.Length));
        if (brokenCrc != "成员")
        {
            w.Write(new byte[] { 10, 1 });
            w.Write(brokenCrc == "Folder" ? crc ^ 1 : crc);
        }
        w.Write((byte)0);
        if (brokenCrc == "成员")
        {
            w.Write(new byte[] { 8, 10, 1 });
            w.Write(crc ^ 1);
            w.Write((byte)0);
        }
        w.Write(new byte[] { 0, 5, 1, 17 });
        byte[] nameBytes = Encoding.Unicode.GetBytes(name + '\0');
        Number(w, 1 + (ulong)nameBytes.Length);
        w.Write((byte)0);
        w.Write(nameBytes);
        w.Write(new byte[] { 0, 0 });
        return WithHeader(packed, directory.ToArray());
    }

    private static byte[] WithHeader(byte[] packed, byte[] header)
    {
        byte[] bytes = new byte[32 + packed.Length + header.Length];
        new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4 }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(12), (ulong)packed.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(20), (ulong)header.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), Crc(header));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), Crc(bytes.AsSpan(12, 20)));
        packed.CopyTo(bytes, 32);
        header.CopyTo(bytes, 32 + packed.Length);
        return bytes;
    }

    private static void Number(BinaryWriter w, ulong value)
    {
        if (value < 0x80) w.Write((byte)value);
        else
        {
            w.Write(byte.MaxValue);
            w.Write(value);
        }
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
        }
        return ~crc;
    }

    // Generated by 7-Zip 26.01 and Windows bsdtar 3.8.4. The original data SHA-256s are asserted above.
    private static byte[] Fixture(string method) => Convert.FromBase64String(method switch
    {
        "Deflate" =>
            "N3q8ryccAASPsAAT8wAAAAAAAAAiAAAAAAAAACHaGQrtybEJgDAQRuFYWNta3hZOYmkTPCQQPMgREHsrG3dyGQUbJzgdQ+Qv3/d8zOxlomYmlRh6" +
            "SjwkVg0yfn+163XUzrntvM0sl9VSvNXtcDgcDofD4XA4/H/+AAAAgTMHrg/TNZE9QMCQzuXLMp8bLzAbL5qetv2Bl9qNN9y3sJeNu0o5DjzDbnxK" +
            "J4iGS+6xyOh7YfCne58WPntwEoQMW+EQA5CmRuhf534Se+6KXnmyH2jGL3Hv4H1mybOdvsxisDMbGXoE6yhv88+3Sh4YawejcSZ0e0lMWqw4eaL3" +
            "wJXpWQMqtrBH2b0rfoUmi0Qc3wa6mgAXBlkBCYCaAAcLAQABIwMBAQVdABAAAAyAzgoB5XVmugAA",
        "LZMA" =>
            "N3q8ryccAATe8PI86wAAAAAAAAAiAAAAAAAAAFk1n2cAMRsLEOR4KxATftlkV399GwhgkaEOltZJsqp8CeMwGAM+/IeMSDHIOw6PEPVK0yeOkafH" +
            "Yjvek2zM7TwJr3OTOMO1uheJDa/6I86iAAAAgTMHrg/Smro9QMCQ00PE4fnoshfsqpGyD7HlScYkslRC/QHTvDkIvxQfcQRB3XPnCsSBvrjOqvXO" +
            "pIvaaGmZe0Fg0QqRFiM5JqnjyKYDdN4T7kv3G9PcbroJbhsp3E/zOLivM8fnGKOpj+BrsiAGGq9hpRU+MVY8Hoj/UkdT5/2VgK0Z8wQ3OXA+O400" +
            "6YJmA4abMgxZtcnL1QdZFwZNAQmAngAHCwEAASMDAQEFXQAQAAAMgM4KAVVO+2YAAA==",
        "LZMA2" =>
            "N3q8ryccAAQynmeY7gAAAAAAAAAiAAAAAAAAAMCxfmXgDLwATF0AMRsLEOR4KxATftlkV399GwhgkaEOltZJsqp8CeMwGAM+/IeMSDHIOw6PEPVK" +
            "0yeOkafHYjvek2zM7TwJr3OTOMO1uheJDa/6I86iAAAAAIEzB64P0vUM/UDAkNL/fWlNkK8LH2awt72+vGI+ILiJlFRYNYQfJ4FsS/uFbs1zga96" +
            "cJC2j8H+uCbSrY3HvmIbiHGeTmaVeJDY29ZTS2Z6CtA5fHsZO221mQyuux710kf+P3NJNQPnLbF6jtr0xnZPqilpKogGb+IYYmS+t6E+MJZYjmgw" +
            "XS70OVqqvOEnPYqQlKYou41rFwZUAQmAmgAHCwEAASMDAQEFXQAQAAAMgM4KAdQMqrUAAA==",
        "BCJ" =>
            "N3q8ryccAAQOlwVDSAIAAAAAAAAjAAAAAAAAAIzvoPbgDLwBoF0AMRsLEOR4KxATftlkV399GwhgkaEOltZJsqp8CeMwGAM+/IqlrSYKZx931nuW" +
            "yEUoNx5mMItiFgQq2zsdDHi/2M1IGoPlSTFkG6W7l1woHXcfg9kK+g4DbexS8xsC0xrM8/QhEwadqLXKGak+tKqygQrg0gvCzNDpU0Tvc9UiYuPm" +
            "Ab0IcdDj1oWMGQSNkgEWLBbbIN2JVDnOAENVfdERMAijADABcaZYk4np4LAOvEnjwM55oz6IIQoG8Ep1uJ4y2Ks0098NMnL5q18epOIL34EVUY3l" +
            "GI3p+AvqN7mlCu3YJ0xuAJbZ24pJLRHj4x3S/lXW7g8W6jjotpVqOGeLuXQQfRecjCbWzDIClQoSwKnI2bY2cP2Ogso38MtlHTaIz7HY84w2/jX+" +
            "PZSHuXUDc+mDZvQulsaXZGTj4/MWRVx8ouiPW96ZOjozjhQ0PqOY5CIGNLFGx+3Up7ON0r6zXEOO3/iEy2Bxmj9IV508wcklRPOVagCYxPGVL+N5" +
            "1GMoQ/fhdyX6Yq/KGFb4ZczNdfiumjJmA0IlrFCvo5yuDAAAAACBMweuD9U7itsXJNHP4/eOJCo0sFEgHGLqIY81QhdCktfjNMVeD/2azDFSum1a" +
            "fXKtUzkRg4GYtDYrpP63dJbRl1RtzuwMSi8k3zk9T3fqGGB1QQ6XpM7uyAJov1Y3rAJVRhVvLVgapb4omOX6wmztsOoiNPOQlZCuqGFMSYPXufoK" +
            "yf7PirCq1ZsrkY6US8XzTD/lATmvjb1FtTYNABcGgagBCYCgAAcLAQABIwMBAQVdABAAAAyAzgoB3cKGJAAA",
        "BCJ2" =>
            "N3q8ryccAAS0EKlqegIAAAAAAAAjAAAAAAAAACSG1HPgBsQARF0AMRsLEOR4KxATftlkV399GwhgkaEOltZJsqp8CeMwGAM+/IlqcyW4euLqJAAP" +
            "fGVXdiHgR6akIK7wQ+Ct5nT+jMkpAAAAAL//+//////////3gQjKfAAAaDXAMGdoUoeP7aOt1w4mkWIm3bRHx8+7UITskdXUcwz1lJSh6NUjKx6S" +
            "mpRt7V4v46FgsZQmhMfEXUlIFXmXFFsxAr4HGA8a3abCmJWJhV3bZNAWxybZaPwbsYlVPcpTzy9sqhEUFCiO7RaJF2quR8tguegvGaDJqUQFktrl" +
            "o3RMvUVeAX+xrB0jBT5IzgD+AxYYELKtWB4eWlQI4/4kyyyUg6Nhh7CnkKmxDXkPTAAAaDOEOUVw2l6XgkZmBZqUk5pDUYCU6nTOnJOSkyRcD3C6" +
            "UfKeYL6I4qTqW04Ufq/VzF+Rb+4yVhcT/orGHsdGCAWOX0Mto7XPwU4HVVuBqqp9keazhFnB4YMqfb7jyJ1NHv7VxZTqq0SUkPSmg0k8RhLCHLJD" +
            "x+8wn9e2MeGN6XwiZQgRETB7jQc0oSkpCiYhzj7tjXRCriik0mK/VQJkXF74RSNdybxvn+lK/WClcncAAIEzB65twuXmCB6qFRwPd/SKNywmdvFO" +
            "Hgal6j7A1jh/ZJ2nerkFjbJ6NIXkVDTOvNqhX5lwd0o5oTAnFeGhELxE1bJwqyEt/YmTPPGazy6iqelKZLAKDjFXhLTTTSEfWpIF+EV9W9tP+u08" +
            "phM8dZVzeCOBD3Wwn1tuhZHXRrzamjhq/IV+inTE/iUngSkLQFeQ5TjUadKq2xibETyiv+LLTrfVurvQ9vtpn2T55HMTtzjWZs5G/X81FwaBvwEJ" +
            "gLsABwsBAAEjAwEBBV0AEAAADID+CgFdunVeAAA=",
        "LockedHeader" =>
            "N3q8ryccAAQxzMo2IAEAAAAAAAA+AAAAAAAAAER6ilKih45nMlkqDzLyUWM+xtPu6Bf0fuITiM7LvhUXQh0sElbkAv0SBAq2qSUYCTxCZcTU1ev6" +
            "CLWrLH9bz3hBTmP3QOKK7Xic1XLWUMrdBiDVDQRKKwvnxaBaXZKJZddV/9w1zQgpmmFDOIocxWRSP1qNAxuclFq4QWkrMhXTiTwAp+Sg9E+6Mj1L" +
            "9oJjGXiH0xMip8UMXd8v1UKoXOrr625JjEcwAc+7bOtM8s/YGHcV1oy/H+VRk43ExKG4/UeudTu3pVbVRE1k3jvbp9o8af/UCWLsgyxR/Nr2wmOV" +
            "RZs+dRF4B4Y2ckxpKs3dB44bGdHEoMMSODSgjzioLwOOc1sX0mPegKwr/YNKApT3RZYFfwNUmZNxAgTNiibo9P+D0xEXBmABCYDAAAcLAQACJAbx" +
            "BwESUw+A+Vom7QBzTJH6+dJyO4OuIwMBAQVdABAAAAEADICygN4KAW71lTAAAA==",
        "LockedMembers" =>
            "N3q8ryccAATtltcgEwEAAAAAAAAiAAAAAAAAAJwJczNJwJG1qiLx0eD7qt4CByq1Taa9pvzfHPaiPNmv1ZrZzXzkluGv0ZF42NYdC1l6xDql4f7O" +
            "ppjGTikUw0cnM1uitAKqI6IQu9wmHU1zDdRNaA/RD0DsS+mhLssDRPvysCYAAIEzB64P04/j/UC7lGQ7OaR652og+7G94NtD9hTQ0gWK2316YI5C" +
            "TYbfus+aeG0khGb3n8u+YI4zGYx4t1DcpWIZl/SjVFYjYwOuWYmPJfOyYGduUiL98qd1y+y6sazPrc8NWntanqP5R98A4s5+syTuTdv2W4bNftNw" +
            "Kr1Rd+DJuPc7g8i8Rg1jr1oBu4SuKdwdEa+HkhAAV/d3nhxn1Jow90y33p3eXtAt0GbHuNn2whcGYAEJgLMABwsBAAEjAwEBBV0AEAAADIDeCgEl" +
            "+15NAAA=",
        "PPMd" =>
            "N3q8ryccAATPwBVb4AAAAAAAAAAiAAAAAAAAAE7e9v4AYgxFRElMEA8q7ylsHp2F1q/V21o8dtQ1MQP1QACoGPXJUqtfMKPfBhcwwOFhyeL/sLiV" +
            "bbOStAAAAAAAAAAAAAAAAIEzB64P0gzKfUDAkNNDxSosbqCfe2rtsBaXWCmcw2gAHRSQk9aTWN5BuGr0JEA0ZPHYZFyxfx/P6kTzffMC+zsfP2CF" +
            "oWeiXIMrOkk3mMVGomSKotXBcuWWiwDOUlbK0BMOBIm0VQuH7xJtcWHQVXlb/kjNFgSusFiAm29vJnXbH/NIXYg6IO5018x1GeDBXyFf3yf/G1G5" +
            "zt9QJxcGQgEJgJ4ABwsBAAEjAwEBBV0AEAAADIDOCgHHixCSAAA=",
        "Split" =>
            "N3q8ryccAATojw1KUA0AAAAAAAAjAAAAAAAAAGhuTa5ibHVlYm94IDd6IHNvbGlkIHJlZ3Jlc3Npb25ibHVlYm94IDd6IHNvbGlkIHJlZ3Jlc3Np" +
            "b25ibHVlYm94IDd6IHNvbGlkIHJlZ3Jlc3Npb25ibHVlYm94IDd6IHNvbGlkIHJlZ3Jlc3Npb25ibHVlYm94IDd6IHNvbGlkIHJlZ3Jlc3Npb25i" +
            "bHVlYm94IDd6IHNvbGlkIHJlZ3Jlc3Npb25ibHVlYm94IDd6IHNvbGlkIHJlZ3Jlc3Npb25Vi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAA" +
            "AJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UB" +
            "AAAAXcNVi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAA" +
            "AJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UBAAAAXcNVi+zoGAAAAJDp8f///3UFD4UB" +
            "AAAAXcNVi+w=",
        "BCJ-LZMA" =>
            "N3q8ryccAAQiPMikSAIAAAAAAAAjAAAAAAAAAEkRcpgAMRsLEOR4KxATftlkV399GwhgkaEOltZJsqp8CeMwGAM+/IqlrSYKZx931nuWyEUoNx5m" +
            "MItiFgQq2zsdDHi/2M1IGoPlSTFkG6W7l1woHXcfg9kK+g4DbexS8xsC0xrM8/QhEwadqLXKGak+tKqygQrg0gvCzNDpU0Tvc9UiYuPmAb0IcdDj" +
            "1oWMGQSNkgEWLBbbIN2JVDnOAENVfdERMAijADABcaZYk4np4LAOvEnjwM55oz6IIQoG8Ep1uJ4y2Ks0098NMnL5q18epOIL34EVUY3lGI3p+Avq" +
            "N7mlCu3YJ0xuAJbZ24pJLRHj4x3S/lXW7g8W6jjotpVqOGeLuXQQfRecjCbWzDIClQoSwKnI2bY2cP2Ogso38MtlHTaIz7HY84w2/jX+PZSHuXUD" +
            "c+mDZvQulsaXZGTj4/MWRVx8ouiPW96ZOjozjhQ0PqOY5CIGNLFGx+3Up7ON0r6zXEOO3/iEy2Bxmj9IV508wcklRPOVagCYxPGVL+N51GMoQ/fh" +
            "dyX6Yq/KGFb4ZczNdfiumjJmA0IlrFCvo5yuDAAAAIEzB64P1TtjJVck0c/j/ms5ObxY9HfIdoc+5+9tvL4Ua7Q1QyS+5nfX9uA5wxw0y7YZMw/M" +
            "XLDvc2/awr/s0tXYZVUbTF4iZi7hNYteMqYehpMx2UKpd7u6NZ1T+qZ7pzMk08kLcc1ieoEZSioxlt87oD8r915Mk45tH7LpnyxLOIbXeO2zusbD" +
            "kUUqeBPmHQOdcqP5oiHWLmWRBQt7vUysojzGABcGgaEBCYCnAAcLAQABIwMBAQVdABAAAAyA3goB2chQIQAA",
        "LZMA2Multi" =>
            "N3q8ryccAAQKvK2K+QMAAAAAAABaAAAAAAAAAGlAT4D/9zIBu10AIRsKpmW8+EncZpNjNr0kbSFsYWy1G5KOoxF0KO76rfrXZGeAbvLSfsFooQkl" +
            "eNjZVXCvRkEwNNViNkLvqbSQ2EGebUdK5pA3w9WPGT/to1uNin3GePRD7EpUabuA856t5EExF9L/JihEDTso39UMwkFIMWpKyZuWorTHq0CWkzXy" +
            "48ZHCf38GuWqfc2JTc+h+WjR8Mo0EG1TISZS9Izr1rl2C8gNRCm7Hvllcr1S3+HI/nkhtagzj2KEfVpRYpJ0SVzEbbKS56DIzgcE7p/epULLiD9c" +
            "AI/QTq8mKJRxHz2PJOFwnqcjX+woy4XRlZiKfiqR8id19xnABphNmP3Yr9WQD8QlU/j1kTYxBaWw7m/BcE1HDNGREaqtYB26zrEnGFxZhulmUli+" +
            "6XasWeTlWwUI+cfarfz7Uit0zR5bIEL53VM9+ClkCTuAyyps37U78MS9Ll+qDz5LZkKQEw7/EJP4cXhZ+AvN/5UoRg+p/Hze+5owLlbAj4Xzg4HA" +
            "ZcQlU/j1kTYxBaWw7m/BcE1HDNGREaqtYB26zrEnGFxZhulmUli+6XasWeTlWwUI+cfarfz7Uit0zRxeCuWf95kBKwDsc1On/b6ufDEan7eNMW5w" +
            "nqcjX+woy4XRlZiKfiqR8id19xnABphNmP3Yr9WQD8QlU/j1kTYxBaWw7m/BcE1HDNGREaqtYB26zrEnGFxZhulmUli+6XasWeTlWwUI+cfarfz7" +
            "Uit0zR5bIEL53VM9+ClkCTuAyyps37U78MS9Ll+qDz5LZkKQEw7/EJP4cXhZ+AvN/5UoRg+p/Hze+5owLlbAj4Xzg4HAZcQlU/j1kTYxBaWw7m/B" +
            "cE1HDNGREaqtYB26zrEnGFxZhulmUli+6XasWeTlWwUI+cfarfz7Uit0zR5bIEL53VM9+ClkCTuAyyps37U78MS9Ll+qDz5LZkKQEw7/EJP4cXhZ" +
            "+AvN/5UoRg+p/Hze+5owLlbAj4Xzg4HAZcQlRvweUpsCcgD/AOxzU6f9vq58MRqft40xbnCepyNf7CjLhdGVmIp+KpHyJ3X3GcAGmE2Y/div1ZAP" +
            "xCVT+PWRNjEFpbDub8FwTUcM0ZERqq1gHbrOsScYXFmG6WZSWL7pdqxZ5OVbBQj5x9qt/PtSK3TNHlsgQvndUz34KWQJO4DLKmzftTvwxL0uX6oP" +
            "PktmQpATDv8Qk/hxeFn4C83/lShGD6n8fN77mjAuVsCPhfODgcBlxCVT+PWRNjEFpbDub8FwTUcM0ZERqq1gHbrOsScYXFmG6WZSWL7pdqxZ5OVb" +
            "BQj5x9qt/PtSK3TNHlsgQvndUz34KWQJO4DLKmzftTvwxLfJFRwAAAABBAYAAQmD+QAHCwEAASEhARUM4EDxWgAICgFoFHKCAAAFARkIAAAAAAAA" +
            "AAARFQBsAGEAcgBnAGUALgBiAGkAbgAAABQKAQCa1dlO4ofdARUGAQAgAAAAAAA=",
        "LockedOnly" =>
            "N3q8ryccAAT5i7RNMAAAAAAAAABqAAAAAAAAALxiNkOv8b8nIT6gwCEDIinBJ77NeWHUlvtNJ+CZs3S+Yre5qaf0jHawhNaWYSIncMU0taQBBAYA" +
            "AQkwAAcLAQACJAbxBwESUw8Q2Te5QZlvHmVxhmBtgVg3ISEBAAEADCqAvQAICgHgyoIBAAAFARkAERUAcABsAGEAaQBuAC4AdAB4AHQAAAAUCgEA" +
            "ns3mFuGH3QEVBgEAIAAAAAAA",
        "PlainDeflate" =>
            "N3q8ryccAAQzaDEzWQAAAAAAAACqAAAAAAAAAFnf26TtybEJgDAQRuFYWNta3hZOYmkTPCQQPMgREHsrG3dyGQUbJzgdQ+Qv3/d8zOxlomYmlRh6" +
            "SjwkVg0yfn+163XUzrntvM0sl9VSvNXtcDgcDofD4XA4/H/+AAEEBgABCVkABwsBAAEDBAEIDIy9AAgNAgmAvQoB4MqCATNnxbAAAAUEDgHADwFA" +
            "GQwAAAAAAAAAAAAAAAARUwBzAHUAYgAAAGUAbQBwAHQAeQAuAGQAYQB0AAAAcABsAGEAaQBuAC4AdAB4AHQAAABzAHUAYgAvAGIAcgBhAG4AYwBo" +
            "AGUAcwAuAGIAaQBuAAAAGQAVEgEAEAAAACAAAAAgAAAAIAAAAAAA",
        "BsdTarDot" =>
            "N3q8ryccAAMyKHwHGQEAAAAAAAAiAAAAAAAAAAnzTbEAMRsLEOR4KxATftlkV399GwhgkaEOltZJsqp8CeMwGAM+/IeMSDHIOw6PEPVK0yeOkafH" +
            "Yjvek2zM7TwJr3OTOMO1uheJDa/6MVlAP//6uPAAAACBMweuD9LbPn1AwJDTQ8Th+eiuiTwiLC++3TfR5NHaJwvUJ0v2UrckwSKTyvvK7NZ/54Xa" +
            "f82Kmq79P4yc8MP7e5dfdy29SzqbJGR2WhAwJzMwTbEyx9fCmRNEG0EUKTIj8KClTcegIhs7AeTbisR4uqYjX12wMD57i1yzVejpe3W6YkqS4B/X" +
            "ouGgHfiAeV9iT/3AYb2EeHiUiybFByk+ZB10UyWhcdpPmodADoxbdGPsztw8cYaI2kORx9OYPkP//hI0ABcGUgEJgMcABwsBAAEjAwEBBV0AAIAA" +
            "DIE8CgG2eMDkAAA=",
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    });
}
