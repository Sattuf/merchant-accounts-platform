namespace Platform.Application;

public sealed record SniffedFile(string MimeType, string Extension, int? WidthPx, int? HeightPx);

/// <summary>Identifies uploads from their first bytes (never from the file name) and reads image dimensions.</summary>
public static class FileSniffer
{
    public static SniffedFile? Sniff(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            // IHDR: width and height are big-endian at offsets 16 and 20.
            var w = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
            var h = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
            return new SniffedFile("image/png", ".png", w > 0 ? w : null, h > 0 ? h : null);
        }
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            var (w, h) = JpegSize(data);
            return new SniffedFile("image/jpeg", ".jpg", w, h);
        }
        if (data.Length >= 5 && data[..5].SequenceEqual("%PDF-"u8))
        {
            return new SniffedFile("application/pdf", ".pdf", null, null);
        }
        return null;
    }

    private static (int?, int?) JpegSize(ReadOnlySpan<byte> data)
    {
        var i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF) { i++; continue; }
            var marker = data[i + 1];
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; }
            var length = (data[i + 2] << 8) | data[i + 3];
            // SOF0..SOF15 except DHT (C4), JPG (C8) and DAC (CC) carry the frame size.
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                var h = (data[i + 5] << 8) | data[i + 6];
                var w = (data[i + 7] << 8) | data[i + 8];
                return (w > 0 ? w : null, h > 0 ? h : null);
            }
            if (length < 2) break;
            i += 2 + length;
        }
        return (null, null);
    }
}
