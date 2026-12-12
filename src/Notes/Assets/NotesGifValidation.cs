using System.Buffers.Binary;

namespace framework_backend;

public static class NotesGifValidation
{
    public static int Validate(byte[] bytes, NotesAssetOptions options)
    {
        Require(bytes, 0, 13);
        var width = ReadDimension(bytes, 6);
        var height = ReadDimension(bytes, 8);
        if (width < 1 || height < 1 || width > options.MaxDimension || height > options.MaxDimension ||
            (long)width * height > options.MaxDecodedPixels)
            throw DimensionsExceeded();
        var position = 13;
        SkipColorTable(bytes, ref position, bytes[10]);
        var frames = 0;
        while (position < bytes.Length)
        {
            switch (bytes[position++])
            {
                case 0x3b:
                    if (frames == 0) throw Malformed();
                    return frames;
                case 0x21:
                    Require(bytes, position, 1);
                    position++;
                    SkipBlocks(bytes, ref position);
                    break;
                case 0x2c:
                    Require(bytes, position, 9);
                    var left = ReadDimension(bytes, position);
                    var top = ReadDimension(bytes, position + 2);
                    var frameWidth = ReadDimension(bytes, position + 4);
                    var frameHeight = ReadDimension(bytes, position + 6);
                    if (frameWidth < 1 || frameHeight < 1 || left + frameWidth > width || top + frameHeight > height ||
                        ++frames > options.MaxFrames || (long)width * height * frames > options.MaxDecodedPixels)
                        throw DimensionsExceeded();
                    var packed = bytes[position + 8];
                    position += 9;
                    SkipColorTable(bytes, ref position, packed);
                    Require(bytes, position, 1);
                    if (bytes[position++] is < 2 or > 8) throw Malformed();
                    SkipBlocks(bytes, ref position);
                    break;
                default:
                    throw Malformed();
            }
        }
        throw Malformed();
    }

    private static int ReadDimension(byte[] bytes, int position) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(position, 2));

    private static void SkipColorTable(byte[] bytes, ref int position, byte packed)
    {
        var length = (packed & 0x80) == 0 ? 0 : 3 * (2 << (packed & 7));
        Require(bytes, position, length);
        position += length;
    }

    private static void SkipBlocks(byte[] bytes, ref int position)
    {
        while (true)
        {
            Require(bytes, position, 1);
            var length = bytes[position++];
            if (length == 0) return;
            Require(bytes, position, length);
            position += length;
        }
    }

    private static void Require(byte[] bytes, int position, int length)
    {
        if (position > bytes.Length - length) throw Malformed();
    }

    private static NotesAssetException Malformed() =>
        new("invalid_asset_image", "GIF frame container is malformed or incomplete.", 415);

    private static NotesAssetException DimensionsExceeded() =>
        new("asset_dimensions_exceeded", "Encoded GIF frame bounds or pixel budget exceed the configured limits.", 413);
}
