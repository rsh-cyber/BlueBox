using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace BlueBox.Core;

internal readonly record struct PeImageLayout(bool HasSignature, bool HasValidHeader, long RawSectionEnd)
{
    internal static PeImageLayout Inspect(Stream source, Func<int, bool>? reserveProbe = null)
    {
        const int dosSize = 64, coffSize = 24, sectionSize = 40;
        long saved = source.Position;
        long size = Math.Min(source.Length, int.MaxValue);
        Span<byte> dos = stackalloc byte[dosSize];
        try
        {
            if (size < dosSize || reserveProbe?.Invoke(dosSize) == false) return default;
            source.Position = 0;
            if (source.ReadAtLeast(dos, dosSize, false) != dosSize ||
                !dos.StartsWith("MZ"u8)) return default;

            long peOffset = BinaryPrimitives.ReadUInt32LittleEndian(dos[60..]);
            if (peOffset < dosSize || peOffset > size - coffSize || reserveProbe?.Invoke(coffSize) == false)
                return default;
            Span<byte> coff = stackalloc byte[coffSize];
            source.Position = peOffset;
            if (source.ReadAtLeast(coff, coffSize, false) != coffSize ||
                !coff.StartsWith("PE\0\0"u8)) return default;

            // Keep the scanner's bounded header probe before allowing PEReader to read the section table.
            var signatureOnly = new PeImageLayout(true, false, 0);
            int sections = BinaryPrimitives.ReadUInt16LittleEndian(coff[6..]);
            int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(coff[20..]);
            int tableBytes = optionalSize + sections * sectionSize;
            long tableEnd = peOffset + coffSize + tableBytes;
            if (sections > 96 || optionalSize > 4096 || tableEnd > size ||
                tableBytes > 0 && reserveProbe?.Invoke(tableBytes) == false)
                return signatureOnly;

            source.Position = 0;
            try
            {
                using var reader = new PEReader(source, PEStreamOptions.LeaveOpen, (int)size);
                var headers = reader.PEHeaders;
                if (headers.PEHeader is not { } optional) return signatureOnly;

                long headerEnd = Math.Max(tableEnd, (uint)optional.SizeOfHeaders);
                long rawEnd = 0;
                foreach (var section in headers.SectionHeaders)
                {
                    long length = (uint)section.SizeOfRawData;
                    if (length == 0) continue;
                    long start = (uint)section.PointerToRawData;
                    if (start < headerEnd || start > source.Length - length)
                        return new PeImageLayout(true, true, 0);
                    rawEnd = Math.Max(rawEnd, start + length);
                }
                return new PeImageLayout(true, true, rawEnd);
            }
            catch (Exception error) when (error is BadImageFormatException or EndOfStreamException or ArgumentOutOfRangeException)
            {
                return signatureOnly;
            }
        }
        finally
        {
            source.Position = saved;
        }
    }
}
