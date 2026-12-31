using System.Buffers.Binary;

namespace sif.agent.Services;

/// <summary>
/// Recognizes the image formats that OpenAI-compatible vision models accept
/// (PNG, JPEG, GIF and WebP) by their content, and loads them as chat images.
/// </summary>
internal static class ImageFiles
{
    /// <summary>Largest image sent to a model; providers commonly reject larger ones.</summary>
    public const long MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>
    /// Returns whether the file starts like a supported image. Cheap: reads the
    /// first bytes only, so it can be checked before deciding how to read a file.
    /// </summary>
    public static bool HasImageSignature(string path)
    {
        Span<byte> header = stackalloc byte[16];
        int read;
        using (var stream = File.OpenRead(path))
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return SignatureMediaType(header[..read]) is not null;
    }

    /// <summary>
    /// Loads an image file. Returns null with an error when the file is too large
    /// or is not a complete image of a supported format.
    /// </summary>
    public static ChatImage? TryLoad(string path, out string? error)
    {
        var size = new FileInfo(path).Length;
        if (size > MaxImageBytes)
        {
            error = $"Image file is {FormatSize(size)}, larger than the {FormatSize(MaxImageBytes)} limit for sending to the model.";
            return null;
        }

        return FromBytes(File.ReadAllBytes(path), path, out error);
    }

    /// <summary>
    /// Wraps image bytes from any source, such as an MCP tool result or the clipboard.
    /// The media type is taken from the content, not from what the source claims.
    /// </summary>
    public static ChatImage? FromBytes(ReadOnlySpan<byte> data, string source, out string? error)
    {
        if (data.Length > MaxImageBytes)
        {
            error = $"Image is {FormatSize(data.Length)}, larger than the {FormatSize(MaxImageBytes)} limit for sending to the model.";
            return null;
        }

        if (!TryIdentify(data, out var mediaType, out var width, out var height))
        {
            error = "Not a PNG, JPEG, GIF or WebP image, or the image is incomplete.";
            return null;
        }

        error = null;
        return new ChatImage(mediaType, Convert.ToBase64String(data), source, width, height);
    }

    /// <summary>
    /// Identifies a supported image from its bytes and reads its dimensions.
    /// Fails for truncated images whose header cannot be read.
    /// </summary>
    internal static bool TryIdentify(ReadOnlySpan<byte> data, out string mediaType, out int width, out int height)
    {
        mediaType = SignatureMediaType(data) ?? "";
        width = height = 0;

        switch (mediaType)
        {
            case "image/png":
                // The IHDR chunk always comes first: length, "IHDR", width, height.
                if (data.Length < 24 || !data[12..16].SequenceEqual("IHDR"u8))
                    return false;
                width = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
                height = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
                break;

            case "image/gif":
                if (data.Length < 10)
                    return false;
                width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
                height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
                break;

            case "image/webp":
                if (!TryReadWebpSize(data, out width, out height))
                    return false;
                break;

            case "image/jpeg":
                if (!TryReadJpegSize(data, out width, out height))
                    return false;
                break;

            default:
                return false;
        }

        return width > 0 && height > 0;
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} bytes",
    };

    private static string? SignatureMediaType(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]))
            return "image/png";
        if (data.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]))
            return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
            return "image/gif";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return null;
    }

    private static bool TryReadWebpSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 30)
            return false;

        var chunk = data[12..16];
        if (chunk.SequenceEqual("VP8 "u8))
        {
            // Lossy: a key frame starts with a start code, then 14-bit sizes.
            if (data[23] != 0x9d || data[24] != 0x01 || data[25] != 0x2a)
                return false;
            width = BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3fff;
            height = BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3fff;
            return true;
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            // Lossless: a signature byte, then 14-bit sizes minus one, packed.
            if (data[20] != 0x2f)
                return false;
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
            width = (int)(bits & 0x3fff) + 1;
            height = (int)((bits >> 14) & 0x3fff) + 1;
            return true;
        }

        if (chunk.SequenceEqual("VP8X"u8))
        {
            // Extended: 24-bit canvas sizes minus one.
            width = (data[24] | data[25] << 8 | data[26] << 16) + 1;
            height = (data[27] | data[28] << 8 | data[29] << 16) + 1;
            return true;
        }

        return false;
    }

    private static bool TryReadJpegSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        var i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xff)
                return false;

            var marker = data[i + 1];
            if (marker == 0xff)
            {
                i++; // fill byte
                continue;
            }

            if (marker is 0x01 or (>= 0xd0 and <= 0xd8))
            {
                i += 2; // markers without a length
                continue;
            }

            if (marker is 0xd9 or 0xda)
                return false; // end of image or start of scan before any frame header

            // Start-of-frame markers, other than DHT, JPG and DAC, hold the size.
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                height = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]);
                return true;
            }

            i += 2 + BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
        }

        return false;
    }
}
