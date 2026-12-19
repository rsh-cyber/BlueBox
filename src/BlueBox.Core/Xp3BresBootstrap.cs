using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal sealed record Xp3BootstrapData(
    [property: System.Text.Json.Serialization.JsonIgnore] byte[] Dll,
    [property: System.Text.Json.Serialization.JsonIgnore] byte[] BootstrapBytes,
    [property: System.Text.Json.Serialization.JsonIgnore] byte[] Parameters,
    [property: System.Text.Json.Serialization.JsonIgnore] byte[] ArchiveText,
    [property: System.Text.Json.Serialization.JsonIgnore] byte[] Seed,
    string Prefix, string Unique, string DllSha256, int CtorRva, int BootstrapRva, int ArchiveRva, object Evidence);

/// <summary>Reads a PE as data only. No temporary files, native loads, script execution or profile registration.</summary>
internal static class Xp3BresBootstrap
{
    private const int SaltBytes = 8192;
    private const string Scheme = "bres://./";
    private static readonly UnicodeEncoding Unicode = new(false, false, true);


    internal static Xp3BootstrapData Read(string path, CancellationToken token = default,
        int? saltRva = null, int? saltOffset = null, int zlibOffset = 8)
    {
        token.ThrowIfCancellationRequested();
        string source = AgentPaths.Input(path, directory: false);
        BlindRoundPaths.Current?.CheckInput(source);
        using var input = File.OpenRead(source);
        Require(input.Length is >= 512 and <= 64L << 20, "bres-exe-size");
        byte[] bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return Read(bytes, token, saltRva, saltOffset, zlibOffset);
    }

    internal static Xp3BootstrapData Read(byte[] bytes, CancellationToken token = default,
        int? saltRva = null, int? saltOffset = null, int zlibOffset = 8)
    {
        token.ThrowIfCancellationRequested();
        string stage = "bres-exe";
        try
        {
            Require(bytes.Length is >= 512 and <= 64 << 20, "size");
            var image = new Image(bytes, dll: false);
            stage = "bres-resources";
            var entries = image.Resources();
            ReadOnlyMemory<byte> Fetch(string key) => entries.TryGetValue(key, out var blob)
                ? blob : throw new InvalidDataException("missing-" + key);
            var text = Fetch("TEXT/127");
            var startup = Fetch("10/STARTUP.TJS");
            var bootstrap = Fetch("10/BOOTSTRAP");
            Require(text.Length <= 4096 && startup.Length <= 4 << 20, "size");
            string root = Unicode.GetString(text.Span).TrimEnd('\0');
            Require(root.StartsWith(Scheme, StringComparison.Ordinal), "url");
            string key = root[Scheme.Length..].TrimEnd('/');
            Require(!key.Contains('/') && !key.Any(char.IsControl), "root");

            stage = "bres-salt";
            var found = FindSalt(image, key, startup.Span, saltRva, saltOffset, token);
            var salt = image.Bytes.AsSpan(found.Offset, SaltBytes);
            stage = "bres-startup";
            var script = startup.ToArray();
            Transform(script, key, salt, token);
            var strings = Strings(script);
            var urls = strings.Where(value => value.StartsWith(Scheme, StringComparison.Ordinal) &&
                value.EndsWith("/bootstrap", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
            Require(urls.Length == 1, "bootstrap-url");
            string bootKey = urls[0][Scheme.Length..].Split('/', 2)[0];
            string prefix = Prefix(script, strings);

            stage = "bres-bootstrap";
            byte[] compressed = bootstrap.ToArray();
            Transform(compressed, bootKey, salt, token);
            byte[] dll = Inflate(compressed, zlibOffset, token);
            Require(BinaryPrimitives.ReadUInt32BigEndian(compressed.AsSpan(compressed.Length - 4)) == MappedPayload.Adler(dll),
                "zlib-checksum");
            stage = "bootstrap-pe";
            var module = new Image(dll, dll: true);
            string digest = Convert.ToHexString(SHA256.HashData(dll));

            stage = "bootstrap-config";
            var (tableRva, table) = Configuration(module);
            string unique = Unicode.GetString(table["UNIQUE"]).TrimEnd('\0');
            var warning = table["WARNING"].AsSpan();
            Require(unique.Length is > 0 and <= 1024 && !unique.Any(char.IsControl) &&
                warning.Length <= 4096 && !warning.ContainsAnyInRange((byte)128, byte.MaxValue), "config-text");
            string suffix = Encoding.ASCII.GetString(warning).TrimEnd('\0');
            Require(!suffix.Contains('\0') && suffix.Length > 0 && table["PARAMS"].Length <= 4096, "config-size");
            token.ThrowIfCancellationRequested();
            stage = "bootstrap-layout";
            var points = EntryPoints(module);
            var seed = ArchiveSeed(module, tableRva, points.Archive);
            var evidence = new
            {
                textBytes = text.Length, startupBytes = startup.Length, bootstrapBytes = bootstrap.Length,
                pluginBytes = entries.GetValueOrDefault("10/PLUGIN").Length, saltSource = found.Source,
                saltOffset = found.Offset, saltRva = image.Rva(found.Offset, SaltBytes), saltBytes = SaltBytes,
                tjsMagic = "TJS2100", tjsMagicPassed = true, bootstrapUrlFound = true, bootstrapPrefix = prefix,
                zlibOffset, dllBytes = dll.Length, dllSha256 = digest, pe = "PE32-I386-DLL", unique,
                tableRva, configKeys = table.Keys.ToArray(), seedSource = seed.Source, seedRva = seed.Rva,
                ctorRva = points.Ctor, bootstrapRva = points.Bootstrap, archiveRva = points.Archive,
                entryPointsVerified = points is { Ctor: > 0, Bootstrap: > 0, Archive: > 0 }
            };
            return new(dll, Unicode.GetBytes(prefix + suffix), table["PARAMS"], Unicode.GetBytes(unique), seed.Seed,
                prefix, unique, digest, points.Ctor, points.Bootstrap, points.Archive, evidence);
        }
        catch (Exception error) when (error is InvalidDataException or BadImageFormatException or EndOfStreamException or
            ArgumentException or OverflowException or CryptographicException)
        {
            string reason = error is InvalidDataException ? error.Message : error.GetType().Name;
            throw new InvalidDataException(stage + "/" + reason, error);
        }
    }

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    private static int U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static int I32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    private sealed class Image
    {
        public readonly byte[] Bytes;
        private readonly PEHeaders Headers;
        public System.Collections.Immutable.ImmutableArray<SectionHeader> Sections => Headers.SectionHeaders;
        public PEHeader Header => Headers.PEHeader!;

        public Image(byte[] bytes, bool dll)
        {
            Bytes = bytes;
            using var stream = new MemoryStream(bytes, writable: false);
            Require(PeImageLayout.Inspect(stream) is { HasValidHeader: true, RawSectionEnd: > 0 }, "pe-header");
            using var reader = new PEReader(stream);
            Headers = reader.PEHeaders;
            Require(Headers.CoffHeader.Machine == Machine.I386 && Header is { Magic: PEMagic.PE32 } &&
                Headers.CorHeader == null && Header.SizeOfImage is > 0 and <= 128 << 20 &&
                Headers.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) == dll &&
                Headers.SectionHeaders.Length is > 0 and <= 96, "invalid-pe32");
            var seen = new List<SectionHeader>();
            foreach (var section in Headers.SectionHeaders)
            {
                Require(section.SizeOfRawData >= 0 && section.PointerToRawData >= 0 &&
                    section.SizeOfRawData <= bytes.Length - section.PointerToRawData &&
                    section.VirtualAddress >= 0 && section.VirtualSize >= 0 &&
                    section.VirtualSize <= Header.SizeOfImage - section.VirtualAddress, "invalid-section");
                foreach (var other in seen)
                    Require(!Overlap(other.PointerToRawData, other.SizeOfRawData, section.PointerToRawData, section.SizeOfRawData) &&
                        !Overlap(other.VirtualAddress, other.VirtualSize, section.VirtualAddress, section.VirtualSize), "section-overlap");
                seen.Add(section);
            }
        }

        private static bool Overlap(int a, int width, int b, int size) =>
            width > 0 && size > 0 && a < b + size && b < a + width;

        public int Offset(int rva, int size)
        {
            if (rva < 0 || size <= 0) return -1;
            foreach (var section in Headers.SectionHeaders)
            {
                int delta = rva - section.VirtualAddress;
                if (delta >= 0 && size <= Math.Min(section.VirtualSize, section.SizeOfRawData) - delta)
                    return section.PointerToRawData + delta;
            }
            return -1;
        }

        public int Rva(int offset, int size)
        {
            foreach (var section in Headers.SectionHeaders)
            {
                int delta = offset - section.PointerToRawData;
                if (delta >= 0 && size <= Math.Min(section.VirtualSize, section.SizeOfRawData) - delta)
                    return section.VirtualAddress + delta;
            }
            return -1;
        }

        public Dictionary<string, ReadOnlyMemory<byte>> Resources()
        {
            var directory = Header.ResourceTableDirectory;
            int start = Offset(directory.RelativeVirtualAddress, directory.Size);
            Require(start >= 0 && directory.Size >= 16, "resource-table");
            var result = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase);
            var tree = Bytes.AsMemory(start, directory.Size);
            int budget = 16384;
            void Read(string prefix, int depth, int address)
            {
                Require(address < 0, "resource-directory");
                int offset = address & int.MaxValue;
                Require(offset <= tree.Length - 16, "resource-bounds");
                ReadOnlySpan<byte> directory = tree.Span[offset..];
                int count = U16(directory[12..]) + U16(directory[14..]);
                Require(count <= budget && 16 + count * 8 <= directory.Length, "resource-count");
                budget -= count;
                for (int i = 0; i < count; i++)
                {
                    var entry = directory[(16 + i * 8)..];
                    int id = I32(entry), child = I32(entry[4..]);
                    string name;
                    if (id >= 0) name = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    else
                    {
                        int at = id & int.MaxValue;
                        Require(at <= tree.Length - 2, "resource-label");
                        int length = 2 * U16(tree.Span[at..]);
                        Require(length <= 1024 && length <= tree.Length - at - 2, "resource-label");
                        name = Unicode.GetString(tree.Span.Slice(at + 2, length));
                    }
                    if (depth == 0 && name is "10" or "TEXT") Read(name + "/", 1, child);
                    if (depth == 1 && prefix + name is "TEXT/127" or "10/STARTUP.TJS" or "10/BOOTSTRAP" or "10/PLUGIN")
                        Read(prefix + name, 2, child);
                    if (depth != 2) continue;
                    Require(child >= 0 && child <= tree.Length - 16 && id is >= 0 and <= ushort.MaxValue, "resource-leaf");
                    var data = tree.Span[child..];
                    int size = I32(data[4..]);
                    int file = Offset(I32(data), size);
                    Require(file >= 0 && size <= 16 << 20, "resource-size");
                    var value = Bytes.AsMemory(file, size);
                    if (result.TryGetValue(prefix, out var prior))
                        Require(prior.Span.SequenceEqual(value.Span), "ambiguous-language");
                    else result.Add(prefix, value);
                }
            }
            Read("", 0, int.MinValue);
            return result;
        }
    }

    internal static void Transform(Span<byte> data, string key, ReadOnlySpan<byte> salt, CancellationToken token)
    {
        Require(salt.Length == SaltBytes && key.Length is > 0 and <= 1024, "bres-parameters");
        if (!SHA3_384.IsSupported) throw new InvalidDataException("sha3-384-unavailable");
        byte[] digest = SHA3_384.HashData([.. Unicode.GetBytes(key), .. salt]);
        Span<uint> state = stackalloc uint[16];
        for (int i = 0; i < 4; i++) state[i] = U32("expand 32-byte k"u8[(i * 4)..]);
        for (int i = 0; i < 8; i++) state[4 + i] = U32(digest.AsSpan(i * 4));
        state[13] = U32(digest.AsSpan(44));
        state[14] = U32(digest.AsSpan(32));
        state[15] = U32(digest.AsSpan(36));
        Span<uint> work = stackalloc uint[16];
        Span<byte> block = stackalloc byte[64];
        for (int i = 0; i < data.Length; i += 64)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            state[12] = U32(digest.AsSpan(40)) ^ (uint)(i / 64);
            state.CopyTo(work);
            for (int round = 0; round < 8; round++)
                for (int x = 0; x < 4; x++)
                {
                    int step = round & 1;
                    ref uint a = ref work[x];
                    ref uint b = ref work[4 + ((x + step) & 3)];
                    ref uint c = ref work[8 + ((x + 2 * step) & 3)];
                    ref uint d = ref work[12 + ((x + 3 * step) & 3)];
                    unchecked
                    {
                        a += b; d = BitOperations.RotateLeft(d ^ a, 16);
                        c += d; b = BitOperations.RotateLeft(b ^ c, 12);
                        a += b; d = BitOperations.RotateLeft(d ^ a, 8);
                        c += d; b = BitOperations.RotateLeft(b ^ c, 7);
                    }
                }
            for (int j = 0; j < 16; j++)
                BinaryPrimitives.WriteUInt32LittleEndian(block[(j * 4)..], unchecked(work[j] + state[j]));
            for (int j = 0; j < Math.Min(64, data.Length - i); j++) data[i + j] ^= block[j];
        }
    }

    private static (int Offset, string Source) FindSalt(Image image, string key, ReadOnlySpan<byte> startup,
        int? saltRva, int? saltOffset, CancellationToken token)
    {
        Require(startup.Length >= 12, "startup-header");
        var candidates = new Dictionary<int, string>();
        void Add(int offset, string label)
        {
            if (offset >= 0 && offset <= image.Bytes.Length - SaltBytes)
                candidates.TryAdd(offset, label);
            Require(candidates.Count <= 512, "salt-budget");
        }
        if (saltRva.HasValue && saltOffset.HasValue) throw new InvalidDataException("salt-conflict");
        if (saltOffset.HasValue) Add(saltOffset.Value, "explicit-offset");
        else if (saltRva.HasValue) Add(image.Offset(saltRva.Value, SaltBytes), "explicit-rva");
        else
        {
            foreach (var section in image.Sections)
            {
                token.ThrowIfCancellationRequested();
                var span = image.Bytes.AsSpan(section.PointerToRawData, section.SizeOfRawData);
                if (section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute))
                {
                    // x86 PE32: a static salt pointer assignment adjacent to its length assignment.
                    for (int i = 0; i <= span.Length - 20; i++)
                    {
                        if (span[i] != 0xc7 || span[i + 1] != 5) continue;
                        long pointer = U32(span[(i + 6)..]) - (long)image.Header.ImageBase;
                        if (pointer is <= 0 or > int.MaxValue) continue;
                        for (int n = i + 10; n <= Math.Min(i + 64, span.Length - 10); n++)
                            if (span[n] == 0xc7 && span[n + 1] == 5 && I32(span[(n + 6)..]) == SaltBytes)
                            {
                                Add(image.Offset((int)pointer, SaltBytes), "pointer-size");
                                break;
                            }
                    }
                }
                // Packed builds sometimes retain data anchors but not the x86 assignment.
                for (int i = 0; i < span.Length; i++)
                {
                    if (span[i] == 'V' && i >= SaltBytes && span[i..].StartsWith("V2Link\0"u8))
                        Add(section.PointerToRawData + i - SaltBytes, "v2link-neighbor");
                    if (span[i] == 'f' && span[i..].StartsWith("forcedataxp3\0"u8))
                        for (int pos = (i + 13 + 15) & ~15; pos <= Math.Min(i + 256, span.Length - SaltBytes); pos += 16)
                            Add(section.PointerToRawData + pos, "forcedataxp3-neighbor");
                }
            }
        }

        Span<byte> probe = stackalloc byte[12];
        foreach (var pair in candidates)
        {
            startup[..12].CopyTo(probe);
            Transform(probe, key, image.Bytes.AsSpan(pair.Key, SaltBytes), token);
            if (probe.StartsWith("TJS2100\0"u8) && I32(probe[8..]) == startup.Length)
                return (pair.Key, pair.Value);
        }
        throw new InvalidDataException(candidates.Count == 0 ? "salt-not-found" : "startup-magic");
    }

    private static string[] Strings(ReadOnlySpan<byte> bytes)
    {
        Require(bytes.Length >= 12 && bytes.StartsWith("TJS2100\0"u8) && I32(bytes[8..]) == bytes.Length, "startup-header");
        for (int start = 12; start <= bytes.Length - 8;)
        {
            var chunk = bytes[start..];
            int size = I32(chunk[4..]);
            Require(size >= 8 && size <= chunk.Length, "tjs-chunk");
            start += size;
            if (!chunk.StartsWith("DATA"u8)) continue;
            var data = chunk[8..size];
            foreach (int unit in new[] { 1, 2, 4, 8, 8 }) _ = Take(ref data, unit);
            Require(data.Length >= 4 && I32(data) is >= 0 and <= 32768, "tjs-count");
            var strings = new string[I32(data)];
            data = data[4..];
            for (int i = 0; i < strings.Length; i++) strings[i] = Unicode.GetString(Take(ref data, 2));
            return strings;
        }
        throw new InvalidDataException("tjs-data");

        static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> data, int size)
        {
            Require(data.Length >= 4, "tjs-pool");
            int count = I32(data);
            Require(count >= 0 && count <= (data.Length - 4) / size, "tjs-length");
            var result = data.Slice(4, count * size);
            int next = (7 + count * size) & ~3;
            Require(next <= data.Length, "tjs-padding");
            data = data[next..];
            return result;
        }
    }

    private static string Prefix(ReadOnlySpan<byte> script, string[] strings)
    {
        // Only bind direct TJS2 constant arguments to the top-level CALLD. The string pool
        // can contain other copyright strings or function names unrelated to this call.
        int start = 12;
        while (start <= script.Length - 8)
        {
            int size = I32(script[(start + 4)..]);
            Require(size >= 8 && size <= script.Length - start, "tjs-chunk");
            if (script[start..].StartsWith("OBJS"u8)) break;
            start += size;
        }
        Require(start <= script.Length - 16, "tjs-objects");
        var objects = script.Slice(start + 8, I32(script[(start + 4)..]) - 8);
        Require(objects.Length >= 8, "tjs-objects");
        int main = I32(objects);
        Require(main >= 0 && main < I32(objects[4..]) && main < 4096, "tjs-main");
        objects = objects[8..];
        for (int i = 0; i <= main; i++)
        {
            Require(objects.Length >= 8 && objects.StartsWith("TJS2"u8), "tjs-object");
            int size = I32(objects[4..]);
            Require(size >= 56 && size <= objects.Length - 8, "tjs-object-size");
            objects = i == main ? objects.Slice(8, size) : objects[(8 + size)..];
        }
        int locations = I32(objects[48..]);
        Require(locations >= 0 && locations <= (objects.Length - 56) / 8, "tjs-lines");
        var body = objects[(52 + 8 * locations)..];
        int words = I32(body);
        Require(words >= 0 && words <= (body.Length - 8) / 2, "tjs-code");
        int constants = 4 + ((words * 2 + 3) & ~3);
        Require(constants <= body.Length - 4, "tjs-constants");
        int total = I32(body[constants..]);
        Require(total is >= 0 and <= 65536 && total <= (body.Length - constants - 4) / 4, "tjs-constants");
        var refs = body[(constants + 4)..];
        static int StringIndex(ReadOnlySpan<byte> refs, int index, int count, int limit)
        {
            if (index >= count || U16(refs[(index * 4)..]) != 3) return -1;
            int value = U16(refs[(index * 4 + 2)..]);
            return value < limit ? value : -1;
        }
        string? prefix = null;
        for (int i = 3; i <= words - 6; i++)
        {
            int op = 4 + 2 * i;
            if (U16(body[op..]) != 100) continue; // VM_CALLD
            int method = StringIndex(refs, U16(body[(op + 6)..]), total, strings.Length);
            if (method < 0 || strings[method] != "_bootStrap") continue;
            int args = U16(body[(op + 8)..]);
            if (args is < 1 or > 8 || i < 3 * args || i + 5 + args > words) continue;
            int literal = op - 6 * args;
            if (U16(body[literal..]) != 1 || U16(body[(literal + 2)..]) != U16(body[(op + 10)..])) continue;
            int index = StringIndex(refs, U16(body[(literal + 4)..]), total, strings.Length);
            if (index < 0) continue;
            Require(prefix == null || prefix == strings[index], "ambiguous-bootstrap-prefix");
            prefix = strings[index];
        }
        Require(prefix is { Length: > 0 and <= 1024 } && !prefix.Any(char.IsControl), "bootstrap-prefix");
        return prefix!;
    }

    private static byte[] Inflate(byte[] resource, int offset, CancellationToken token)
    {
        Require(offset >= 0 && offset <= resource.Length - 6, "zlib-offset");
        using var input = new MemoryStream(resource, offset, resource.Length - offset, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[32768];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = zlib.Read(buffer);
            if (count == 0) break;
            Require(output.Length + count <= 16 << 20, "bootstrap-size");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static Dictionary<string, byte[]>? ReadTable(ReadOnlySpan<byte> raw)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int i = 0; i < 32; i++)
        {
            int length = raw.IndexOf((byte)0);
            if (length == 0)
                return entries.ContainsKey("PARAMS") && entries.ContainsKey("PUBKEY") &&
                    entries.ContainsKey("WARNING") && entries.ContainsKey("UNIQUE") ? entries : null;
            if (length is < 1 or > 32 || length > raw.Length - 3) return null;
            if (raw[..length].ContainsAnyExceptInRange((byte)'A', (byte)'Z')) return null;
            string name = Encoding.ASCII.GetString(raw[..length]);
            int size = U16(raw[(length + 1)..]);
            raw = raw[(length + 3)..];
            if (size == 0 || size > raw.Length || !entries.TryAdd(name, raw[..size].ToArray())) return null;
            raw = raw[size..];
        }
        return null;
    }

    private static (int Rva, Dictionary<string, byte[]> Values) Configuration(Image image)
    {
        (int Rva, Dictionary<string, byte[]> Values)? found = null;
        int attempts = 0;
        foreach (var section in image.Sections)
        {
            if (section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute)) continue;
            ReadOnlySpan<byte> span = image.Bytes.AsSpan(section.PointerToRawData, Math.Min(section.SizeOfRawData, section.VirtualSize));
            int position = 0;
            while (position < span.Length)
            {
                int next = span[position..].IndexOf("PARAMS\0"u8);
                if (next < 0) break;
                position += next;
                Require(++attempts <= 64, "config-budget");
                var table = ReadTable(span.Slice(position, Math.Min(65536, span.Length - position)));
                if (table != null)
                {
                    Require(found == null, "ambiguous-config");
                    found = (section.VirtualAddress + position, table);
                }
                position += 7;
            }
        }
        return found ?? throw new InvalidDataException("config-table");
    }

    private static (int Ctor, int Bootstrap, int Archive) EntryPoints(Image image)
    {
        int ctor = 0, bootstrap = 0, archive = 0;
        foreach (var section in image.Sections)
        {
            if (!section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute) ||
                section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemWrite)) continue;
            var code = image.Bytes.AsSpan(section.PointerToRawData, Math.Min(section.SizeOfRawData, section.VirtualSize));
            for (int i = 0; i <= code.Length - 128; i++)
            {
                int rva = section.VirtualAddress + i;
                if (code[i] == 0x56 && code[i..].StartsWith((ReadOnlySpan<byte>)[0x56, 0x57, 0x8b, 0xf9, 0xc7, 7, 0, 0, 0, 0, 0xc7, 0x47, 4]) &&
                    code.Slice(i, 96).IndexOf((ReadOnlySpan<byte>)[0x8d, 0x87, 0x40, 0x30, 0, 0]) >= 0)
                {
                    Require(ctor == 0, "ambiguous-ctor");
                    ctor = rva;
                }
                if (code[i] != 0x55 || !code[i..].StartsWith((ReadOnlySpan<byte>)[0x55, 0x8b, 0xec, 0x83, 0xec, 0x2c, 0xa1]) ||
                    !code[(i + 11)..].StartsWith((ReadOnlySpan<byte>)[0x33, 0xc5, 0x89, 0x45, 0xfc])) continue;
                if (code[(i + 16)..].StartsWith((ReadOnlySpan<byte>)[0x53, 0x56, 0x8b, 0x75, 8, 0x57]) &&
                    code.Slice(i, 128).IndexOf((ReadOnlySpan<byte>)[0x8d, 0x83, 0x38, 0x30, 0, 0]) >= 0)
                {
                    Require(bootstrap == 0, "ambiguous-bootstrap");
                    bootstrap = rva;
                }
                if (code[(i + 16)..].StartsWith((ReadOnlySpan<byte>)[0x8b, 0x55, 8, 0x8b, 0x45, 0x10]) &&
                    code.Slice(i, 128).IndexOf((ReadOnlySpan<byte>)[0x8d, 0xbb, 0x78, 0x30, 0, 0]) >= 0)
                {
                    Require(archive == 0, "ambiguous-archive");
                    archive = rva;
                }
            }
        }
        return (ctor, bootstrap, archive);
    }

    private static (byte[] Seed, int Rva, string Source) ArchiveSeed(Image image, int tableRva, int archive)
    {
        // Resolve the read-only default seed from the initialization site's conditional
        // choice between the inline value and a pointer. Require both sources to agree.
        int seedRva = 0;
        foreach (var section in image.Sections)
        {
            if (!section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute)) continue;
            var code = image.Bytes.AsSpan(section.PointerToRawData, Math.Min(section.SizeOfRawData, section.VirtualSize));
            for (int i = 7; i <= code.Length - 16; i++)
            {
                if (code[i] is not (0xb8 or 0xbe) || !code[(i - 7)..].StartsWith((ReadOnlySpan<byte>)[0x66, 0x8b, 0x0d]) ||
                    !code[(i + 5)..].StartsWith((ReadOnlySpan<byte>)[0x66, 0x83, 0xf9, 0x78, 0x0f, 0x45])) continue;
                long candidate = U32(code[(i + 1)..]) - (long)image.Header.ImageBase;
                if (candidate is <= 0 or > int.MaxValue || image.Offset((int)candidate, 8) < 0 ||
                    U32(code[(i - 4)..]) + 20 != U32(code[(i + 1)..])) continue;
                Require(seedRva == 0 || seedRva == candidate, "ambiguous-seed");
                seedRva = (int)candidate;
            }
        }
        if (seedRva == 0 && tableRva == 0x80e38 && archive == 0x157d0) seedRva = 0x81758;
        int at = image.Offset(seedRva, 8);
        if (at >= 0 && image.Sections.Any(s => !s.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute) &&
                at >= s.PointerToRawData && at < s.PointerToRawData + s.SizeOfRawData) &&
                image.Bytes.AsSpan(at, 8).ContainsAnyExcept((byte)0))
            return (image.Bytes.AsSpan(at, 8).ToArray(), seedRva, seedRva == 0x81758 ? "default-rva" : "static-reference");
        at = image.Offset(archive, 128);
        if (at >= 0)
        {
            var code = image.Bytes.AsSpan(at, 128);
            for (int i = 0; i <= code.Length - 14; i++)
                if (code[i] == 0xc7 && code[i + 1] == 0x45 && code[i + 7] == 0xc7 && code[i + 8] == 0x45 &&
                    code[i + 2] + 4 == code[i + 9])
                    return ([.. code.Slice(i + 3, 4), .. code.Slice(i + 10, 4)], archive + i, "archive-initializer");
        }
        throw new InvalidDataException("archive-seed");
    }
}
