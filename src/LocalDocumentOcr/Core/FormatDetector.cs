using System.IO.Compression;
using System.Text;

namespace LocalDocumentOcr.Core;

internal enum DocFormat { Unknown, Pdf, Png, Jpeg, Webp, Tiff, Bmp, Gif, Docx, Xlsx, Pptx, Odt, Doc, Rtf, Txt, Heic }

internal sealed record FormatDetection(DocFormat Format, string DetectedBy, string? Warning);

/// <summary>
/// Decides the format from the bytes first (magic numbers / container contents), and only falls
/// back to the name, extension or MIME type when the bytes are ambiguous. A wrong or missing
/// extension therefore never sends a file down the wrong path.
/// </summary>
internal static class FormatDetector
{
    public static FormatDetection Detect(ReadOnlySpan<byte> b, string? nameOrMime)
    {
        var hinted = FromHint(nameOrMime);
        var sniffed = Sniff(b, out var by);

        if (sniffed == DocFormat.Unknown)
        {
            return hinted == DocFormat.Unknown
                ? new FormatDetection(DocFormat.Unknown, "none", null)
                : new FormatDetection(hinted, "extension",
                    "Format could not be confirmed from the file content; using the file name/MIME hint.");
        }

        string? warning = null;
        if (hinted != DocFormat.Unknown && hinted != sniffed && !(hinted == DocFormat.Txt))
            warning = $"File name/MIME suggests '{Name(hinted)}' but the content is '{Name(sniffed)}'; using the content.";
        return new FormatDetection(sniffed, by, warning);
    }

    private static DocFormat Sniff(ReadOnlySpan<byte> b, out string by)
    {
        by = "magic-bytes";
        if (b.Length < 4) { by = "none"; return DocFormat.Unknown; }

        // PDF: the header may be preceded by junk (some generators/emailers); the spec allows 1024 bytes.
        if (IndexOf(b[..Math.Min(b.Length, 1024)], "%PDF-"u8) >= 0) return DocFormat.Pdf;
        if (b.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })) return DocFormat.Png;
        if (b.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return DocFormat.Jpeg;
        if (b.Length >= 12 && b.StartsWith("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8)) return DocFormat.Webp;
        if (b.StartsWith(new byte[] { 0x49, 0x49, 0x2A, 0x00 }) || b.StartsWith(new byte[] { 0x4D, 0x4D, 0x00, 0x2A }) ||
            b.StartsWith(new byte[] { 0x49, 0x49, 0x2B, 0x00 }) || b.StartsWith(new byte[] { 0x4D, 0x4D, 0x00, 0x2B }))
            return DocFormat.Tiff; // classic + BigTIFF
        if (b.StartsWith("BM"u8) && b.Length > 14) return DocFormat.Bmp;
        if (b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8)) return DocFormat.Gif;
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = Encoding.ASCII.GetString(b.Slice(8, 4));
            if (brand is "heic" or "heix" or "mif1" or "msf1" or "hevc" or "avif") return DocFormat.Heic;
        }
        if (b.StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 })) return DocFormat.Doc; // OLE2 (doc/xls/ppt)
        if (b.StartsWith("{\\rtf"u8)) return DocFormat.Rtf;
        if (b.StartsWith("PK\x03\x04"u8))
        {
            by = "container-inspection";
            return SniffZip(b);
        }
        if (LooksLikeText(b)) { by = "content-heuristic"; return DocFormat.Txt; }
        by = "none";
        return DocFormat.Unknown;
    }

    private static DocFormat SniffZip(ReadOnlySpan<byte> b)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(b.ToArray(), writable: false), ZipArchiveMode.Read);
            bool contentTypes = false;
            foreach (var e in zip.Entries)
            {
                var n = e.FullName;
                if (n == "[Content_Types].xml") contentTypes = true;
                else if (n.StartsWith("word/", StringComparison.Ordinal)) return DocFormat.Docx;
                else if (n.StartsWith("xl/", StringComparison.Ordinal)) return DocFormat.Xlsx;
                else if (n.StartsWith("ppt/", StringComparison.Ordinal)) return DocFormat.Pptx;
                else if (n == "mimetype")
                {
                    using var s = new StreamReader(e.Open());
                    if (s.ReadToEnd().Contains("opendocument.text", StringComparison.Ordinal)) return DocFormat.Odt;
                }
            }
            _ = contentTypes;
        }
        catch (InvalidDataException) { }
        return DocFormat.Unknown;
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> b)
    {
        var s = b[..Math.Min(b.Length, 8192)];
        if (s.StartsWith(new byte[] { 0xFF, 0xFE }) || s.StartsWith(new byte[] { 0xFE, 0xFF })) return true; // UTF-16 BOM
        int control = 0;
        foreach (var c in s)
        {
            if (c == 0) return false;
            if (c < 0x09 || (c > 0x0D && c < 0x20 && c != 0x1B)) control++;
        }
        if (control > s.Length / 100) return false;
        try { new UTF8Encoding(false, true).GetString(s.Length == b.Length ? s : TrimPartialUtf8(s)); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    private static ReadOnlySpan<byte> TrimPartialUtf8(ReadOnlySpan<byte> s)
    {
        int end = s.Length;
        for (int i = 1; i <= 3 && i <= s.Length; i++)
        {
            var c = s[s.Length - i];
            if ((c & 0xC0) == 0x80) continue;    // continuation byte
            if ((c & 0x80) != 0) end = s.Length - i; // lead byte of a cut sequence
            break;
        }
        return s[..end];
    }

    public static DocFormat FromHint(string? nameOrMime)
    {
        if (string.IsNullOrWhiteSpace(nameOrMime)) return DocFormat.Unknown;
        var h = nameOrMime.Trim().ToLowerInvariant();
        if (h.Contains('/') && !h.Contains('.'))
        {
            return h switch
            {
                "application/pdf" => DocFormat.Pdf,
                "image/png" => DocFormat.Png,
                "image/jpeg" or "image/jpg" or "image/pjpeg" => DocFormat.Jpeg,
                "image/webp" => DocFormat.Webp,
                "image/tiff" or "image/tif" => DocFormat.Tiff,
                "image/bmp" or "image/x-ms-bmp" => DocFormat.Bmp,
                "image/gif" => DocFormat.Gif,
                "image/heic" or "image/heif" or "image/avif" => DocFormat.Heic,
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => DocFormat.Docx,
                "application/msword" => DocFormat.Doc,
                "application/rtf" or "text/rtf" => DocFormat.Rtf,
                "text/plain" => DocFormat.Txt,
                _ => DocFormat.Unknown,
            };
        }
        var dot = h.LastIndexOf('.');
        var ext = dot >= 0 ? h[(dot + 1)..] : h;
        return ext switch
        {
            "pdf" => DocFormat.Pdf,
            "png" => DocFormat.Png,
            "jpg" or "jpeg" or "jpe" or "jfif" => DocFormat.Jpeg,
            "webp" => DocFormat.Webp,
            "tif" or "tiff" => DocFormat.Tiff,
            "bmp" or "dib" => DocFormat.Bmp,
            "gif" => DocFormat.Gif,
            "heic" or "heif" or "avif" => DocFormat.Heic,
            "docx" or "docm" or "dotx" => DocFormat.Docx,
            "doc" or "dot" => DocFormat.Doc,
            "xlsx" => DocFormat.Xlsx,
            "pptx" => DocFormat.Pptx,
            "odt" => DocFormat.Odt,
            "rtf" => DocFormat.Rtf,
            "txt" or "text" or "csv" or "md" => DocFormat.Txt,
            _ => DocFormat.Unknown,
        };
    }

    public static string Name(DocFormat f) => f.ToString().ToLowerInvariant();

    public static string? Mime(DocFormat f) => f switch
    {
        DocFormat.Pdf => "application/pdf",
        DocFormat.Png => "image/png",
        DocFormat.Jpeg => "image/jpeg",
        DocFormat.Webp => "image/webp",
        DocFormat.Tiff => "image/tiff",
        DocFormat.Bmp => "image/bmp",
        DocFormat.Gif => "image/gif",
        DocFormat.Heic => "image/heic",
        DocFormat.Docx => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        DocFormat.Doc => "application/msword",
        DocFormat.Xlsx => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        DocFormat.Pptx => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        DocFormat.Odt => "application/vnd.oasis.opendocument.text",
        DocFormat.Rtf => "application/rtf",
        DocFormat.Txt => "text/plain",
        _ => null,
    };

    private static int IndexOf(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle) => hay.IndexOf(needle);
}
