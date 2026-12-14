using System.Text;
using LocalDocumentOcr.Core;
using LocalDocumentOcr.Layout;
using LocalDocumentOcr.Ocr;
using LocalDocumentOcr.Output;

namespace LocalDocumentOcr.Extractors;

/// <summary>Plain text (UTF-8/UTF-16 with BOM, else UTF-8). Form feeds (\f) separate pages.</summary>
internal static class TextExtractor
{
    public static void Extract(ExtractionContext ctx)
    {
        string text;
        using (var reader = new StreamReader(new MemoryStream(ctx.Bytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
            text = reader.ReadToEnd();
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        var pages = text.Split('\f');
        ctx.Result.Document.PageCount = pages.Length;
        foreach (var p in PageWindow.Pages(ctx, pages.Length, TimeSpan.FromSeconds(1)))
        {
            var t = pages[p - 1].Trim('\n');
            var page = new PageResult
            {
                PageNumber = p, Source = "txt", Unit = "none", Text = t,
                Lines = t.Split('\n').Where(l => l.Trim().Length > 0)
                    .Select(l => new LineResult { Text = l, Script = Scripts.Dominant(l) }).ToList(),
            };
            PageAssembler.FillStats(page);
            if (page.Lines.Count == 0) page.Status = "empty";
            ctx.Result.Pages.Add(page);
        }
    }
}

/// <summary>A failure that maps to a documented error code in the JSON.</summary>
internal sealed class ExtractionException : Exception
{
    public string Code { get; }
    public ExtractionException(string code, string message) : base(message) => Code = code;
}

/// <summary>Formats that cannot be read in-process, with what to do instead.</summary>
internal static class Unsupported
{
    public static ExtractionException For(DocFormat f) => f switch
    {
        DocFormat.Doc => new("LEGACY_OFFICE_FORMAT",
            "Legacy binary Office files (.doc/.xls/.ppt) are not parsed in-process: there is no maintained, " +
            "license-friendly .NET reader for them and ODC cannot run LibreOffice. Save as .docx or PDF " +
            "(Word 'Save As', or LibreOffice headless 'soffice --convert-to docx' on your own server) and resend."),
        DocFormat.Rtf => new("UNSUPPORTED_FORMAT", "RTF is not supported. Save as .docx or PDF and resend."),
        DocFormat.Xlsx or DocFormat.Pptx or DocFormat.Odt => new("UNSUPPORTED_FORMAT",
            $"{FormatDetector.Name(f).ToUpperInvariant()} is not supported by this action. Export to PDF and resend."),
        DocFormat.Heic => new("UNSUPPORTED_FORMAT",
            "HEIC/HEIF/AVIF photos cannot be decoded on the ODC runtime. Capture as JPEG (iPhone: Settings > Camera > " +
            "Formats > Most Compatible) or convert in the browser before upload."),
        _ => new("UNSUPPORTED_FORMAT",
            "The file type could not be recognised. Supported: PDF, PNG, JPEG, WEBP, TIFF, BMP, GIF, DOCX, TXT."),
    };
}
