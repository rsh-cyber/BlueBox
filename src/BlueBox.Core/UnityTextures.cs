using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record UnityTextureLayout(string Name, int Width, int Height, int Format,
        int InlineOffset, int InlineSize, string StreamPath, long StreamOffset, long StreamSize);

    private static UnityTextureLayout ReadUnityTextureLayout(UnityFields fields, string name, UnityVersion unity)
    {
        Check(unity.Major >= 2);
        if (unity.AtLeast(2017, 3))
        {
            fields.Skip(4); // m_ForcedFallbackFormat
            fields.Flag(); // m_DownscaleFallback
            if (unity.AtLeast(2020, 2)) fields.Flag(); // m_IsAlphaChannelOptional
            fields.Align();
        }
        int width = fields.Int(), height = fields.Int();
        fields.Skip(unity.AtLeast(2020) ? 8 : 4); // m_CompleteImageSize and optionally m_MipsStripped
        int format = fields.Int();
        if (unity.AtLeast(5, 2)) fields.Skip(4); // m_MipCount
        else fields.Flag(); // m_MipMap
        if (unity.AtLeast(2, 6)) fields.Flag(); // m_IsReadable
        if (unity.AtLeast(2020)) fields.Flag(); // m_IsPreProcessed
        if (unity.AtLeast(2019, 3)) fields.Flag(); // m_IgnoreMasterTextureLimit / m_IgnoreMipmapLimit
        if (unity.AtLeast(3) && !unity.AtLeast(5, 5)) fields.Flag(); // m_ReadAllowed
        if (unity.AtLeast(2022, 2))
        {
            fields.Align();
            fields.AlignedString(); // m_MipmapLimitGroupName
        }
        bool streamingMipmaps = unity.AtLeast(2018, 2);
        if (streamingMipmaps) fields.Flag();
        fields.Align();
        if (streamingMipmaps) fields.Skip(4); // m_StreamingMipmapsPriority
        fields.Skip(8); // m_ImageCount and m_TextureDimension
        fields.Skip(unity.AtLeast(2017) ? 24 : 16); // GLTextureSettings
        if (unity.AtLeast(3)) fields.Skip(4); // m_LightmapFormat
        if (unity.AtLeast(3, 5)) fields.Skip(4); // m_ColorSpace
        if (unity.AtLeast(2020, 2))
        {
            fields.Skip(fields.Int()); // m_PlatformBlob
            fields.Align();
        }

        int inlineSize = fields.Int();
        Check(inlineSize >= 0 && inlineSize <= fields.Remaining);
        if (inlineSize != 0 || !unity.AtLeast(5, 3))
            return new(name, width, height, format, fields.Position, inlineSize, "", 0, 0);
        long offset = unity.AtLeast(2020) ? fields.Long() : fields.UInt();
        uint size = fields.UInt();
        string path = fields.AlignedString();
        return new(name, width, height, format, 0, 0, path, offset, size);
    }

    private static UnityTextureLayout ReadUnityTextureTree(UnityFields fields, UnityTypeNode[] tree, CancellationToken token)
    {
        string name = "", path = "";
        int? width = null, height = null, format = null;
        int inlineAt = 0, inlineSize = 0;
        long streamAt = 0, streamSize = 0;
        bool imageField = false;
        for (int i = 1; i < tree.Length; i = tree[i].End)
        {
            var node = tree[i];
            switch (node.Name)
            {
                case "m_Name": Check(node.Type == "string"); name = fields.AlignedString(); break;
                case "m_Width": width = TextureInteger(node, fields, width); break;
                case "m_Height": height = TextureInteger(node, fields, height); break;
                case "m_TextureFormat": format = TextureInteger(node, fields, format); break;
                case "image data" or "m_ImageData":
                    Check(!imageField);
                    (inlineAt, inlineSize) = SkipUnityByteArray(fields, tree, i);
                    imageField = true;
                    break;
                case "m_StreamData":
                    for (int j = i + 1; j < node.End; j = tree[j].End)
                    {
                        var member = tree[j];
                        switch (member.Name)
                        {
                            case "offset":
                                Check(member.Size is 4 or 8);
                                streamAt = member.Size == 8 ? fields.Long() : fields.UInt();
                                break;
                            case "size":
                                Check(member.Size is 4 or 8);
                                streamSize = member.Size == 8 ? fields.Long() : fields.UInt();
                                break;
                            case "path":
                                Check(member.Type == "string");
                                path = fields.AlignedString();
                                break;
                            default:
                                SkipUnityTreeNode(fields, tree, j, token);
                                break;
                        }
                        if ((member.Flags & UnityAlign) != 0) fields.Align();
                    }
                    break;
                default:
                    SkipUnityTreeNode(fields, tree, i, token);
                    break;
            }
            if ((node.Flags & UnityAlign) != 0) fields.Align();
        }
        Check(width.HasValue && height.HasValue && format.HasValue && imageField);
        return new(name, width.GetValueOrDefault(), height.GetValueOrDefault(), format.GetValueOrDefault(),
            inlineAt, inlineSize, path, streamAt, streamSize);

        static int TextureInteger(UnityTypeNode node, UnityFields fields, int? previous)
        {
            Check(node.Size == 4 && previous == null);
            return fields.Int();
        }
    }

    private static void AddUnityTexture(DirectoryReader reader, UnityTextureLayout texture, string name, UnityObject obj)
    {
        int w = texture.Width, h = texture.Height, format = texture.Format;
        if (w == 0 && h == 0 && texture.InlineSize == 0 && texture.StreamSize == 0 && texture.StreamPath.Length == 0)
            return; // Unity generates empty placeholders for some font textures.

        int topMip = LegacyPictures.UnityTextureByteCount(w, h, format);
        var frame = new FrameGeometry(0, 0, w, h, format);
        if (texture.InlineSize > 0)
        {
            Check(texture.StreamSize == 0 && texture.InlineSize >= topMip &&
                texture.InlineSize <= LegacyCompression.MaxOutput && texture.InlineSize <= obj.Size - texture.InlineOffset);
            reader.Add(name, obj.Offset + texture.InlineOffset, texture.InlineSize, Storage.UnityTexture, frame: frame);
        }
        else
        {
            Check(texture.StreamSize >= topMip && texture.StreamSize <= LegacyCompression.MaxOutput);
            var region = UnityExternal(reader, texture.StreamPath, texture.StreamOffset, texture.StreamSize);
            reader.Add(name, texture.StreamOffset, texture.StreamSize, Storage.UnityTexture, regions: [region], frame: frame);
        }
    }
}

internal static partial class LegacyPictures
{
    private const int UnityMaxPixels = 32 * 1024 * 1024;

    internal static int UnityTextureByteCount(int width, int height, int format)
    {
        Need(width > 0 && height > 0 && (long)width * height <= UnityMaxPixels);
        if (format is 10 or 12 or 25)
            return ((width + 3) / 4) * ((height + 3) / 4) * (format == 10 ? 8 : 16);
        return width * height * UnityBytesPerPixel(format);
    }

    private static int UnityBytesPerPixel(int format) => format switch
    {
        1 or 63 => 1,
        2 or 6 or 7 or 62 => 2,
        3 => 3,
        4 or 5 or 14 => 4,
        _ => throw new InvalidDataException("Unity Texture2D 纹理编码 " + format.ToString(CultureInfo.InvariantCulture) + " 待核。")
    };

    internal static byte[] UnityTexture(int width, int height, int format, byte[] bytes, CancellationToken token)
    {
        int topMip = UnityTextureByteCount(width, height, format);
        Need(bytes.Length >= topMip);
        var input = bytes.AsSpan(0, topMip);
        byte[] pixels;
        switch (format)
        {
            case 10 or 12:
                pixels = new byte[width * height * 4];
                DdsBlocks(input, width, height, format == 10 ? 1 : 5, pixels, token);
                break;
            case 25:
                pixels = new byte[width * height * 4];
                Bc7Texture.Decode(input, width, height, pixels, token);
                break;
            case 14:
                pixels = topMip == bytes.Length ? bytes : input.ToArray();
                break;
            default:
                pixels = new byte[width * height * 4];
                DecodeUnityLinearTexture(input, pixels, width, height, format, token);
                break;
        }
        return PgdPng.Encode(new() { Width = width, Height = height, Bgra = pixels }, UnityMaxPixels, bottomUp: true, token);
    }

    private static void DecodeUnityLinearTexture(ReadOnlySpan<byte> input, Span<byte> pixels,
        int width, int height, int format, CancellationToken token)
    {
        int bytesPerPixel = UnityBytesPerPixel(format);
        for (int y = 0, src = 0, dst = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++, src += bytesPerPixel, dst += 4)
            {
                switch (format)
                {
                    case 1:
                        pixels[dst] = pixels[dst + 1] = pixels[dst + 2] = 255;
                        pixels[dst + 3] = input[src];
                        break;
                    case 2:
                        int argb = U(input, src);
                        for (int c = 0; c < 4; c++) pixels[dst + c] = (byte)(17 * ((argb >> (4 * c)) & 15));
                        break;
                    case 3 or 4:
                        pixels[dst] = input[src + 2];
                        pixels[dst + 1] = input[src + 1];
                        pixels[dst + 2] = input[src];
                        pixels[dst + 3] = format == 3 ? (byte)255 : input[src + 3];
                        break;
                    case 5:
                        pixels[dst] = input[src + 3];
                        pixels[dst + 1] = input[src + 2];
                        pixels[dst + 2] = input[src + 1];
                        pixels[dst + 3] = input[src];
                        break;
                    case 6 or 63:
                        byte gray = format == 6 ? (byte)(U(input, src) / 257) : input[src];
                        pixels[dst] = pixels[dst + 1] = pixels[dst + 2] = gray;
                        pixels[dst + 3] = 255;
                        break;
                    case 7:
                        int rgb = U(input, src);
                        int blue = rgb & 31, green = (rgb >> 5) & 63, red = rgb >> 11;
                        pixels[dst] = (byte)((blue << 3) | (blue >> 2));
                        pixels[dst + 1] = (byte)((green << 2) | (green >> 4));
                        pixels[dst + 2] = (byte)((red << 3) | (red >> 2));
                        pixels[dst + 3] = 255;
                        break;
                    case 62:
                        pixels[dst] = 0;
                        pixels[dst + 1] = input[src + 1];
                        pixels[dst + 2] = input[src];
                        pixels[dst + 3] = 255;
                        break;
                }
            }
        }
    }
}
