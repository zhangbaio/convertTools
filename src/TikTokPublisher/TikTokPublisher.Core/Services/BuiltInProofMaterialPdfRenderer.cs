using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using DrawingBlip = DocumentFormat.OpenXml.Drawing.Blip;

namespace TikTokPublisher.Core.Services;

internal sealed class BuiltInProofMaterialPdfRenderer : ITikTokProofMaterialPdfRenderer
{
    internal const string LayoutVersion = "builtin-pdf-v2";
    private const string FontFamily = "TimestampNotoSerif";
    private const double Margin = 66;
    private const double BodyLineHeight = 20;
    private const double SealBoxSize = 88;

    public string Name => "内置 PDF";

    public Task RenderAsync(string docxPath, string outputPdfPath, TikTokProofMaterialPdfRenderOptions options,
        CancellationToken cancellationToken) =>
        Task.Run(() => Render(docxPath, outputPdfPath, cancellationToken), cancellationToken);

    private static void Render(string docxPath, string outputPdfPath, CancellationToken ct)
    {
        // OpenXML fills the approved template's text and seal. PDFsharp performs the layout in-process.
        using var source = WordprocessingDocument.Open(docxPath, false);
        var part = source.MainDocumentPart ?? throw new InvalidDataException("内置证明材料模板缺少主文档。");
        var body = part.Document?.Body ?? throw new InvalidDataException("内置证明材料模板缺少正文。");
        if (body.ChildElements.Any(element => element is not (Paragraph or SectionProperties)))
            throw new InvalidDataException("内置 PDF 模式仅支持程序提供的中英文证明材料模板。");

        var paragraphs = body.Elements<Paragraph>().ToArray();
        var text = paragraphs.Select(paragraph => string.Concat(paragraph.Descendants<Text>()
            .Select(run => run.Text)).Trim()).ToArray();
        var titleIndex = Array.FindIndex(text, value => value is "权利声明" or "RIGHTS DECLARATION");
        var sealIndex = Array.FindIndex(paragraphs, paragraph => paragraph.Descendants<DrawingBlip>().Any());
        if (titleIndex < 0 || sealIndex <= titleIndex || text[sealIndex].Length == 0)
            throw new InvalidDataException("内置证明材料模板缺少标题或声明人和签章区域。");
        var sealId = paragraphs[sealIndex].Descendants<DrawingBlip>().First().Embed?.Value;
        if (sealId is null || part.GetPartById(sealId) is not ImagePart sealPart)
            throw new InvalidDataException("内置证明材料模板缺少印章图片。");

        ct.ThrowIfCancellationRequested();
        using var sealStream = NormalizeSeal(sealPart);
        using var seal = XImage.FromStream(sealStream);
        TikTokTimestampCertificateService.EnsureSharedFontResolver();
        if (text[titleIndex] == "权利声明")
        {
            RenderChinese(outputPdfPath, text, titleIndex, sealIndex, seal, ct);
            return;
        }
        using var output = new PdfDocument();
        output.Info.Title = text[titleIndex];
        var normal = new XFont(FontFamily, 12);
        var title = new XFont(FontFamily, 22);
        XGraphics? graphics = null;
        double contentWidth = 0, bottom = 0, y = 0;

        try
        {
            AddPage();
            foreach (var line in text.Take(titleIndex).Where(value => value.Length > 0))
                DrawParagraph(line, normal, XStringAlignment.Near, BodyLineHeight, 0);
            DrawParagraph(text[titleIndex], title, XStringAlignment.Center, 30, 22);
            var bodyParagraphs = BodyParagraphs(text[(titleIndex + 1)..sealIndex]);
            foreach (var paragraph in bodyParagraphs.Take(bodyParagraphs.Count - 1))
                DrawParagraph(paragraph, normal, XStringAlignment.Near, BodyLineHeight, 10);

            var closing = text[(sealIndex + 1)..].Where(value => value.Length > 0).ToArray();
            var signatureLines = Wrap(text[sealIndex], graphics!, normal, contentWidth).ToArray();
            var closingLines = closing.SelectMany(value => Wrap(value, graphics!, normal, contentWidth)).ToArray();
            var signingHeight = (signatureLines.Length + closingLines.Length) * BodyLineHeight + SealBoxSize + 24;
            if (bodyParagraphs.Count > 0)
            {
                var finalParagraph = Wrap(bodyParagraphs[^1], graphics!, normal, contentWidth).ToArray();
                var endingHeight = finalParagraph.Length * BodyLineHeight + 10 + signingHeight;
                if (y + endingHeight > bottom && endingHeight <= bottom - Margin)
                    AddPage();
                DrawLines(finalParagraph, normal, XStringAlignment.Near, BodyLineHeight);
                y += 10;
            }
            if (y + signingHeight > bottom)
                AddPage();
            DrawLines(signatureLines, normal, XStringAlignment.Far, BodyLineHeight);
            y += 6;
            if (y + SealBoxSize + closingLines.Length * BodyLineHeight + 12 > bottom)
                AddPage();
            var scale = SealBoxSize / Math.Max(seal.PixelWidth, seal.PixelHeight);
            var sealWidth = seal.PixelWidth * scale;
            var sealHeight = seal.PixelHeight * scale;
            graphics!.DrawImage(seal, Margin + contentWidth - sealWidth, y, sealWidth, sealHeight);
            y += sealHeight + 8;
            DrawLines(closingLines, normal, XStringAlignment.Far, BodyLineHeight);
        }
        finally
        {
            graphics?.Dispose();
        }

        if (output.PageCount > 1 || text[titleIndex] == "RIGHTS DECLARATION")
        {
            var footerFont = new XFont(FontFamily, 10);
            for (var index = 0; index < output.PageCount; index++)
            {
                ct.ThrowIfCancellationRequested();
                var page = output.Pages[index];
                using var footer = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                footer.DrawString((index + 1).ToString(CultureInfo.InvariantCulture), footerFont, XBrushes.Black,
                    new XRect(0, page.Height.Point - 46, page.Width.Point, 16), XStringFormats.Center);
            }
        }
        ct.ThrowIfCancellationRequested();
        output.Save(outputPdfPath);

        void AddPage()
        {
            ct.ThrowIfCancellationRequested();
            graphics?.Dispose();
            graphics = null;
            var page = output.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            graphics = XGraphics.FromPdfPage(page);
            contentWidth = page.Width.Point - 2 * Margin;
            bottom = page.Height.Point - Margin;
            y = Margin;
        }

        void DrawParagraph(string value, XFont font, XStringAlignment alignment, double lineHeight, double after)
        {
            var lines = Wrap(value, graphics!, font, contentWidth).ToArray();
            DrawLines(lines, font, alignment, lineHeight);
            y += after;
        }

        void DrawLines(IEnumerable<string> lines, XFont font, XStringAlignment alignment, double lineHeight)
        {
            var format = new XStringFormat { Alignment = alignment, LineAlignment = XLineAlignment.Center };
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                if (y + lineHeight > bottom)
                    AddPage();
                graphics!.DrawString(line, font, XBrushes.Black, new XRect(Margin, y, contentWidth, lineHeight), format);
                y += lineHeight;
            }
        }
    }

    private static void RenderChinese(string outputPath, string[] text, int titleIndex, int sealIndex,
        XImage seal, CancellationToken ct)
    {
        const double pageWidth = 595.3, pageHeight = 841.9;
        const double left = 90, right = 505.3, lineHeight = 31.2, lastBaseline = 746;
        const double fontSize = 14.05, firstLineIndent = 42;
        using var output = new PdfDocument();
        output.Info.Title = text[titleIndex];
        XFont font;
        try
        {
            font = new XFont("SimSun", fontSize);
        }
        catch (Exception ex) when (ex.GetBaseException() is FileNotFoundException)
        {
            font = new XFont(FontFamily, fontSize);
        }
        XGraphics? graphics = null;
        double baseline = 0;
        try
        {
            AddPage(92.69);
            graphics!.DrawString(text[titleIndex], font, XBrushes.Black, new XPoint(272.04, baseline));
            baseline = 141.89;
            foreach (var paragraph in text[(titleIndex + 1)..sealIndex].Where(value => value.Length > 0))
            {
                var indented = !paragraph.StartsWith("致：", StringComparison.Ordinal) && paragraph != "本公司郑重承诺：";
                var indent = indented ? firstLineIndent : 0;
                DrawLines(NormalizeChineseSpacing(paragraph), left + indent, left, right);
            }

            var signature = text[sealIndex];
            var signingLines = Wrap(signature, graphics!, font, right - 221.28).ToArray();
            if (baseline + (signingLines.Length + 3) * lineHeight > lastBaseline)
                AddPage(92.69);
            DrawLines(signature, 221.28, 221.28, right);
            var signatureBaseline = baseline - lineHeight;
            const double sealSize = 121.8;
            var scale = sealSize / Math.Max(seal.PixelWidth, seal.PixelHeight);
            graphics!.DrawImage(seal, 424.2, signatureBaseline + 10.27, seal.PixelWidth * scale, seal.PixelHeight * scale);
            baseline += lineHeight;
            foreach (var closing in text[(sealIndex + 1)..].Where(value => value.Length > 0))
            {
                var x = closing.StartsWith('(') ? 328.92 : 258;
                DrawLines(closing, x, x, right);
                baseline += lineHeight;
            }
        }
        finally
        {
            graphics?.Dispose();
        }

        // WPS synthesizes bold for this template by filling and stroking the same SimSun glyphs.
        foreach (var page in output.Pages)
        {
            for (var index = 0; index < page.Contents.Elements.Count; index++)
            {
                if (page.Contents.Elements.GetObject(index) is not PdfDictionary { Stream: { } stream })
                    continue;
                stream.TryUnfilter();
                var operators = Encoding.Latin1.GetString(stream.Value);
                stream.Value = Encoding.Latin1.GetBytes(Regex.Replace(operators, @"(?m)^BT\s*$", "0.4 w\nBT\n2 Tr"));
            }
        }
        ct.ThrowIfCancellationRequested();
        output.Save(outputPath);

        void AddPage(double firstBaseline)
        {
            ct.ThrowIfCancellationRequested();
            graphics?.Dispose();
            graphics = null;
            var page = output.AddPage();
            page.Width = XUnit.FromPoint(pageWidth);
            page.Height = XUnit.FromPoint(pageHeight);
            graphics = XGraphics.FromPdfPage(page);
            baseline = firstBaseline;
        }

        void DrawLines(string value, double firstX, double nextX, double rightEdge)
        {
            var x = firstX;
            foreach (var line in Wrap(value, graphics!, font, rightEdge - nextX, rightEdge - firstX, compressPunctuation: true))
            {
                ct.ThrowIfCancellationRequested();
                if (baseline > lastBaseline)
                    AddPage(92.69);
                DrawChineseLine(line, x, rightEdge);
                baseline += lineHeight;
                x = nextX;
            }
        }

        void DrawChineseLine(string line, double x, double rightEdge)
        {
            var available = rightEdge - x;
            var overrun = graphics!.MeasureString(line, font).Width - available;
            var marks = line.Count(IsCompressiblePunctuation);
            if (overrun <= 0 || marks == 0)
            {
                graphics.DrawString(line, font, XBrushes.Black, new XPoint(x, baseline));
                return;
            }

            var reduction = Math.Min(font.Size / 2, overrun / marks);
            var start = 0;
            for (var index = 0; index < line.Length; index++)
            {
                if (!IsCompressiblePunctuation(line[index]))
                    continue;
                var run = line[start..(index + 1)];
                graphics.DrawString(run, font, XBrushes.Black, new XPoint(x, baseline));
                x += graphics.MeasureString(run, font).Width - reduction;
                start = index + 1;
            }
            if (start < line.Length)
                graphics.DrawString(line[start..], font, XBrushes.Black, new XPoint(x, baseline));
        }
    }

    private static string NormalizeChineseSpacing(string value) =>
        value.Replace("下称 “", "下称“", StringComparison.Ordinal)
            .Replace("处置 (包括", "处置(包括", StringComparison.Ordinal)
            .Replace("方式) 短剧", "方式)短剧", StringComparison.Ordinal)
            .Replace("著作权 (全部", "著作权(全部", StringComparison.Ordinal);

    private static IReadOnlyList<string> BodyParagraphs(IEnumerable<string> rows)
    {
        var paragraphs = rows.Where(value => value.Length > 0).ToList();
        var introduction = paragraphs.FindIndex(value => value.StartsWith("Our company", StringComparison.Ordinal));
        var undertaking = paragraphs.FindIndex(value => value.StartsWith("We solemnly", StringComparison.Ordinal));
        if (introduction >= 0 && undertaking > introduction + 1)
        {
            // The English DOCX wraps the opening sentence across several physical paragraphs.
            paragraphs[introduction] = string.Join(' ', paragraphs.GetRange(introduction, undertaking - introduction));
            paragraphs.RemoveRange(introduction + 1, undertaking - introduction - 1);
        }
        return paragraphs;
    }

    private static IEnumerable<string> Wrap(string value, XGraphics graphics, XFont font, double width,
        double? firstWidth = null, bool compressPunctuation = false)
    {
        var offsets = StringInfo.ParseCombiningCharacters(value);
        for (var start = 0; start < offsets.Length;)
        {
            var fit = start + 1;
            var wordBreak = -1;
            for (var next = fit; next <= offsets.Length; next++)
            {
                var end = next == offsets.Length ? value.Length : offsets[next];
                var candidate = value[offsets[start]..end];
                var spacing = compressPunctuation ? candidate.Count(IsCompressiblePunctuation) * font.Size / 2 : 0;
                if (graphics.MeasureString(candidate, font).Width - spacing > (start == 0 ? firstWidth ?? width : width))
                    break;
                fit = next;
                if (next < offsets.Length && char.IsWhiteSpace(value[offsets[next]]))
                    wordBreak = next;
            }
            if (fit < offsets.Length && wordBreak > start &&
                char.IsAsciiLetterOrDigit(value[offsets[fit] - 1]) &&
                (char.IsAsciiLetterOrDigit(value[offsets[fit]]) || IsClosingPunctuation(value[offsets[fit]])))
                fit = wordBreak;
            while (fit > start + 1 && fit < offsets.Length && IsClosingPunctuation(value[offsets[fit]]))
                fit--;
            while (fit > start + 1 && fit < offsets.Length && "（【《「『“‘([{".Contains(value[offsets[fit - 1]]))
                fit--;

            yield return value[offsets[start]..(fit == offsets.Length ? value.Length : offsets[fit])].TrimEnd();
            start = fit;
            while (start < offsets.Length && char.IsWhiteSpace(value[offsets[start]]))
                start++;
        }
    }

    private static bool IsClosingPunctuation(char value) => "，。！？；：、）】》」』”’.,!?;:)]}".Contains(value);

    private static bool IsCompressiblePunctuation(char value) => value is '，' or '、';

    private static MemoryStream NormalizeSeal(ImagePart seal)
    {
        using var source = seal.GetStream(FileMode.Open, FileAccess.Read);
        using var image = Image.Load<Rgba32>(source);
        if (Math.Max(image.Width, image.Height) > 900)
            image.Mutate(operation => operation.Resize(new ResizeOptions { Size = new Size(900, 900), Mode = ResizeMode.Max }));
        var png = new MemoryStream();
        try
        {
            image.SaveAsPng(png);
            png.Position = 0;
            return png;
        }
        catch
        {
            png.Dispose();
            throw;
        }
    }
}
