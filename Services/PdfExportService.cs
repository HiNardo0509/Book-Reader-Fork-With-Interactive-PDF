using iText.Html2pdf;
using iText.Html2pdf.Resolver.Font;
using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Action;
using iText.Kernel.Pdf.Annot;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Navigation;
using iText.Kernel.Pdf.Xobject;
using iText.Kernel.Utils;
using iText.Layout.Font;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using Path = System.IO.Path;
using Color = iText.Kernel.Colors.Color;

namespace BookViewer.Services
{
    public class PdfExportService
    {
        private readonly BookService _bookService;
        private string? _extractedFontPath;

        public event EventHandler<int>? OnProgress;
        public event EventHandler<string>? OnComplete;
        public event EventHandler<string>? OnError;

        public PdfExportService(BookService bookService)
        {
            _bookService = bookService;
        }

        private sealed class ResourceLinkSpec
        {
            public string Url { get; set; } = "";
            public string Description { get; set; } = "";
            public float X { get; set; }
            public float Y { get; set; }
            public float Width { get; set; } = 28f;
            public float Height { get; set; } = 28f;
        }

        private sealed class InternalJumpSpec
        {
            public int TargetPageIndex { get; set; } = -1;
            public string Description { get; set; } = "";
            public float X { get; set; }
            public float Y { get; set; }
            public float Width { get; set; } = 28f;
            public float Height { get; set; } = 28f;
        }

        private sealed class ToggleButtonSpec
        {
            public float X { get; set; }
            public float Y { get; set; }
            public float Width { get; set; } = 28f;
            public float Height { get; set; } = 28f;
        }

        private sealed class SvgOverlay
        {
            public string PathD { get; set; } = "";
            public float X { get; set; }
            public float Y { get; set; }
            public float W { get; set; }
            public float H { get; set; }
            public float ScaleX { get; set; } = 1.0f;
            public float ScaleY { get; set; } = 1.0f;
        }

        private sealed class RenderedPageData
        {
            public byte[] BasePdfBytes { get; set; } = Array.Empty<byte>();
            public byte[]? AnswersOverlayBytes { get; set; }
            public byte[]? TeacherNotesOverlayBytes { get; set; }
            public string FilePath { get; set; } = "";
            public List<SvgOverlay> Svgs { get; set; } = new();
            public List<ResourceLinkSpec> WebLinks { get; set; } = new();
            public List<InternalJumpSpec> InternalJumps { get; set; } = new();
            public List<ToggleButtonSpec> AnswerToggleButtons { get; set; } = new();
        }

        public async Task ExportBookAsPdfAsync(
            string outputPath,
            bool includeAnswers,
            bool includeTeacherNotes,
            bool includeStudentAnswers)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "BookViewerPdfExport_" + Guid.NewGuid().ToString("N"));
            string stage = "init";
            _extractedFontPath = null;

            try
            {
                if (_bookService == null) { OnError?.Invoke(this, "BookService is not initialized."); return; }

                var pageFiles = _bookService.PageFiles;
                var totalPages = pageFiles?.Count ?? 0;
                if (totalPages == 0 || pageFiles == null) { OnError?.Invoke(this, "No pages to export."); return; }
                if (string.IsNullOrWhiteSpace(outputPath)) { OnError?.Invoke(this, "Invalid output path."); return; }

                var outDir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrWhiteSpace(outDir)) Directory.CreateDirectory(outDir);
                Directory.CreateDirectory(tempDir);

                const float pxToPt = 0.75f;
                var renderedPages = new List<RenderedPageData>(totalPages);
                bool wantAnswers = includeAnswers || includeStudentAnswers;

                for (int i = 0; i < totalPages; i++)
                {
                    stage = $"page {i + 1}: render html";
                    OnProgress?.Invoke(this, (int)((i / (double)totalPages) * 80));

                    var filePath = pageFiles[i];
                    if (string.IsNullOrWhiteSpace(filePath)) continue;

                    string rawHtml = await _bookService.BuildPageHtmlForRenderAsync(
                        filePath, includeAnswers, includeTeacherNotes, includeStudentAnswers) ?? "";

                    var (htmlWidthPx, htmlHeightPx) = ExtractPageDimensions(rawHtml);
                    var pageSize = new PageSize(htmlWidthPx * pxToPt, htmlHeightPx * pxToPt);

                    stage = $"page {i + 1}: extract interactivity";
                    var resourceLinks = await ExtractResourceLinksAsync(filePath, rawHtml, pageSize.GetHeight(), pxToPt);
                    var htmlWebLinks = ExtractHtmlWebLinks(rawHtml, pageSize.GetHeight(), pxToPt);
                    var allWebLinks = resourceLinks.Concat(htmlWebLinks).ToList();
                    var internalJumps = ExtractInternalSplitPaneJumps(rawHtml, pageSize.GetHeight(), pxToPt);
                    var toggleButtons = wantAnswers
                        ? ExtractAnswerToggleButtons(rawHtml, pageSize.GetHeight(), pxToPt)
                        : new List<ToggleButtonSpec>();

                    stage = $"page {i + 1}: extract svgs";
                    var svgs = wantAnswers
                        ? ExtractSvgAnswerOverlays(rawHtml, pageSize.GetHeight(), pxToPt)
                        : new List<SvgOverlay>();

                    stage = $"page {i + 1}: prepare assets";
                    string sharedHtml = await ExtractBase64ImagesAsync(rawHtml, tempDir, i);
                    sharedHtml = SanitizeUris(sharedHtml);

                    var pageDir = Path.GetDirectoryName(filePath);
                    string? baseUri = null;
                    if (!string.IsNullOrWhiteSpace(pageDir) && Directory.Exists(pageDir))
                    {
                        var normalizedDir = pageDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                            + Path.DirectorySeparatorChar;
                        baseUri = new Uri(normalizedDir).AbsoluteUri;
                    }

                    // Pass A: Clean base page (answers & teacher notes hidden so they are not flattened)
                    stage = $"page {i + 1}: html2pdf base";
                    string baseHtml = InjectBasePdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt);
                    byte[] baseBytes = await ConvertHtmlToPdfBytesAsync(baseHtml, pageSize, tempDir, baseUri);

                    // Pass B: Transparent Answers overlay (renders both text .tbred and svg.tbred)
                    byte[]? answersOverlayBytes = null;
                    if (wantAnswers && (HasClassInHtml(sharedHtml, "tbred") || HasClassInHtml(sharedHtml, "redAnswer")))
                    {
                        stage = $"page {i + 1}: html2pdf answers overlay";
                        string ansHtml = InjectOverlayPdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt, isNotes: false);
                        answersOverlayBytes = await ConvertHtmlToPdfBytesAsync(ansHtml, pageSize, tempDir, baseUri);
                    }

                    // Pass C: Transparent Teacher Notes overlay
                    byte[]? notesOverlayBytes = null;
                    if (includeTeacherNotes && HasClassInHtml(sharedHtml, "tbnote"))
                    {
                        stage = $"page {i + 1}: html2pdf notes overlay";
                        string notesHtml = InjectOverlayPdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt, isNotes: true);
                        notesOverlayBytes = await ConvertHtmlToPdfBytesAsync(notesHtml, pageSize, tempDir, baseUri);
                    }

                    renderedPages.Add(new RenderedPageData
                    {
                        BasePdfBytes = baseBytes,
                        AnswersOverlayBytes = answersOverlayBytes,
                        TeacherNotesOverlayBytes = notesOverlayBytes,
                        FilePath = filePath,
                        Svgs = svgs,
                        WebLinks = allWebLinks,
                        InternalJumps = internalJumps,
                        AnswerToggleButtons = toggleButtons
                    });
                }

                if (renderedPages.Count == 0) { OnError?.Invoke(this, "No valid pages were rendered."); return; }

                // 2. Merge clean base pages into memory first
                OnProgress?.Invoke(this, 85);
                byte[] mergedBytes;
                var pageStartNumbers = new List<int>(renderedPages.Count);

                using (var mergedMs = new MemoryStream())
                {
                    using (var writer = new PdfWriter(mergedMs))
                    using (var mergedPdf = new PdfDocument(writer))
                    {
                        var merger = new PdfMerger(mergedPdf);
                        for (int i = 0; i < renderedPages.Count; i++)
                        {
                            stage = $"merge page {i + 1}";
                            pageStartNumbers.Add(mergedPdf.GetNumberOfPages() + 1);

                            using var ms = new MemoryStream(renderedPages[i].BasePdfBytes);
                            using var reader = new PdfReader(ms);
                            using var sourcePdf = new PdfDocument(reader);
                            if (sourcePdf.GetNumberOfPages() > 0)
                                merger.Merge(sourcePdf, 1, sourcePdf.GetNumberOfPages());
                        }
                    }
                    mergedBytes = mergedMs.ToArray();
                }

                // 3. Re-open in stamping mode and add Chrome + Acrobat compatible AcroForm widgets & visible buttons
                OnProgress?.Invoke(this, 92);
                stage = "stamp interactive controls";
                using (var readMs = new MemoryStream(mergedBytes))
                using (var reader = new PdfReader(readMs))
                using (var outWriter = new PdfWriter(outputPath))
                using (var stampedPdf = new PdfDocument(reader, outWriter))
                {
                    var buttonFont = PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD);
                    var acroFields = EnsureAcroForm(stampedPdf, buttonFont);

                    var magenta = new DeviceRgb(228, 4, 119);
                    var blue = new DeviceRgb(29, 78, 216);

                    int totalMerged = stampedPdf.GetNumberOfPages();
                    for (int i = 0; i < renderedPages.Count; i++)
                    {
                        int pageNum = pageStartNumbers[i];
                        if (pageNum < 1 || pageNum > totalMerged) continue;

                        var page = stampedPdf.GetPage(pageNum);
                        if (page == null) continue;

                        var pageRect = page.GetPageSize();
                        var data = renderedPages[i];

                        bool pageHasAnswers = wantAnswers && (data.AnswersOverlayBytes != null || data.Svgs.Count > 0);
                        bool pageHasNotes = includeTeacherNotes && data.TeacherNotesOverlayBytes != null;

                        string ansFieldName = $"ans_overlay_p{pageNum}";
                        string notesFieldName = $"notes_overlay_p{pageNum}";

                        // A. Overlay widgets (placed underneath buttons and links)
                        if (pageHasAnswers)
                        {
                            stage = $"add answers widget page {pageNum}";
                            // Avoid double-drawing SVGs if pdfHTML already rendered the Answers overlay
                            var fallbackSvgs = data.AnswersOverlayBytes == null ? data.Svgs : null;
                            var ansXObj = BuildCombinedOverlayXObject(stampedPdf, pageRect, data.AnswersOverlayBytes, fallbackSvgs);
                            AddOverlayWidgetField(stampedPdf, page, acroFields, ansFieldName, pageRect, ansXObj, startVisible: true);
                        }

                        if (pageHasNotes && data.TeacherNotesOverlayBytes != null)
                        {
                            stage = $"add notes widget page {pageNum}";
                            var notesXObj = BuildCombinedOverlayXObject(stampedPdf, pageRect, data.TeacherNotesOverlayBytes, null);
                            AddOverlayWidgetField(stampedPdf, page, acroFields, notesFieldName, pageRect, notesXObj, startVisible: true);
                        }

                        // B. Always-visible, clickable top-right toggle buttons
                        float btnHeight = 26f;
                        float btnMargin = 12f;
                        float cursorRight = pageRect.GetRight() - btnMargin;
                        float btnY = pageRect.GetTop() - btnHeight - btnMargin;

                        if (pageHasNotes)
                        {
                            stage = $"add notes button page {pageNum}";
                            float btnWidth = 90f;
                            cursorRight -= btnWidth;
                            AddVisibleToggleButton(
                                stampedPdf, page, acroFields,
                                $"btn_toggle_notes_p{pageNum}", "Notes",
                                new Rectangle(cursorRight, btnY, btnWidth, btnHeight),
                                blue, buttonFont, notesFieldName);
                            cursorRight -= 8f;
                        }

                        if (pageHasAnswers)
                        {
                            stage = $"add answers button page {pageNum}";
                            float btnWidth = 96f;
                            cursorRight -= btnWidth;
                            AddVisibleToggleButton(
                                stampedPdf, page, acroFields,
                                $"btn_toggle_ans_p{pageNum}", "Answers",
                                new Rectangle(cursorRight, btnY, btnWidth, btnHeight),
                                magenta, buttonFont, ansFieldName);

                            // Also place visible clickable buttons over any .redbtn coordinates found in HTML
                            for (int b = 0; b < data.AnswerToggleButtons.Count; b++)
                            {
                                var tb = data.AnswerToggleButtons[b];
                                AddVisibleToggleButton(
                                    stampedPdf, page, acroFields,
                                    $"btn_redbtn_p{pageNum}_{b}", "A",
                                    new Rectangle(tb.X, tb.Y, Math.Max(22f, tb.Width), Math.Max(22f, tb.Height)),
                                    magenta, buttonFont, ansFieldName);
                            }
                        }

                        // C. Clickable website links & internal page jumps
                        if (data.WebLinks.Count > 0)
                        {
                            stage = $"add web links page {pageNum}";
                            AddWebLinkAnnotationsToPage(page, data.WebLinks);
                        }

                        if (data.InternalJumps.Count > 0)
                        {
                            stage = $"add internal jumps page {pageNum}";
                            AddInternalJumpAnnotationsToPage(stampedPdf, page, data.InternalJumps, pageStartNumbers);
                        }
                    }

                    stage = "add bookmarks";
                    AddBookmarks(stampedPdf, renderedPages, pageStartNumbers);
                }

                OnProgress?.Invoke(this, 100);
                OnComplete?.Invoke(this, outputPath);
            }
            catch (Exception ex)
            {
                var topFrame = ex.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
                OnError?.Invoke(this, $"[{stage}] {ex.GetType().Name}: {ex.Message}\n{topFrame}");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static PdfArray EnsureAcroForm(PdfDocument pdf, PdfFont defaultFont)
        {
            var catalog = pdf.GetCatalog().GetPdfObject();
            var acroForm = catalog.GetAsDictionary(PdfName.AcroForm);
            if (acroForm == null)
            {
                acroForm = new PdfDictionary();
                acroForm.MakeIndirect(pdf);
                catalog.Put(PdfName.AcroForm, acroForm.GetIndirectReference());
            }

            var fields = acroForm.GetAsArray(PdfName.Fields);
            if (fields == null)
            {
                fields = new PdfArray();
                acroForm.Put(PdfName.Fields, fields);
            }

            var fontDict = new PdfDictionary();
            defaultFont.GetPdfObject().MakeIndirect(pdf);
            fontDict.Put(new PdfName("Helv"), defaultFont.GetPdfObject().GetIndirectReference());

            var dr = new PdfDictionary();
            dr.Put(PdfName.Font, fontDict);
            acroForm.Put(PdfName.DR, dr);
            acroForm.Put(PdfName.DA, new PdfString("/Helv 10 Tf 0 g"));
            acroForm.Put(new PdfName("NeedAppearances"), PdfBoolean.FALSE);

            return fields;
        }

        private PdfFormXObject BuildCombinedOverlayXObject(
            PdfDocument destPdf,
            Rectangle pageRect,
            byte[]? overlayPdfBytes,
            List<SvgOverlay>? svgs)
        {
            var combined = new PdfFormXObject(new Rectangle(0, 0, pageRect.GetWidth(), pageRect.GetHeight()));
            var canvas = new PdfCanvas(combined, destPdf);

            if (overlayPdfBytes != null && overlayPdfBytes.Length > 0)
            {
                using var overlayMs = new MemoryStream(overlayPdfBytes);
                using var overlayReader = new PdfReader(overlayMs);
                using var overlayPdf = new PdfDocument(overlayReader);
                if (overlayPdf.GetNumberOfPages() > 0)
                {
                    var srcForm = overlayPdf.GetPage(1).CopyAsFormXObject(destPdf);
                    canvas.AddXObjectAt(srcForm, 0, 0);
                }
            }

            if (svgs != null && svgs.Count > 0)
            {
                canvas.SaveState();
                canvas.SetStrokeColor(new DeviceRgb(228, 4, 119));
                canvas.SetLineWidth(1.0f);
                foreach (var shape in svgs)
                {
                    DrawSvgPath(canvas, shape);
                    canvas.Stroke();
                }
                canvas.RestoreState();
            }

            canvas.Release();
            combined.MakeIndirect(destPdf);
            return combined;
        }

        private static void AddOverlayWidgetField(
            PdfDocument pdf,
            PdfPage page,
            PdfArray acroFields,
            string fieldName,
            Rectangle rect,
            PdfFormXObject appearanceXObj,
            bool startVisible)
        {
            var widget = new PdfWidgetAnnotation(rect);
            var dict = widget.GetPdfObject();
            dict.MakeIndirect(pdf);

            dict.Put(PdfName.FT, PdfName.Btn);
            dict.Put(PdfName.T, new PdfString(fieldName));
            dict.Put(PdfName.Ff, new PdfNumber(65536 | 1)); // PushButton | ReadOnly
            dict.Put(PdfName.F, new PdfNumber(startVisible ? 4 : 6)); // 4 = Print, 6 = Print | Hidden
            dict.Put(PdfName.H, PdfName.N);
            dict.Put(PdfName.P, page.GetPdfObject().GetIndirectReference());

            var mk = new PdfDictionary();
            mk.Put(new PdfName("TP"), new PdfNumber(1));
            dict.Put(PdfName.MK, mk);

            var ap = new PdfDictionary();
            ap.Put(PdfName.N, appearanceXObj.GetPdfObject().GetIndirectReference());
            dict.Put(PdfName.AP, ap);

            page.AddAnnotation(widget);
            acroFields.Add(dict.GetIndirectReference());
        }

        private static void AddVisibleToggleButton(
            PdfDocument pdf,
            PdfPage page,
            PdfArray acroFields,
            string fieldName,
            string caption,
            Rectangle rect,
            Color bgColor,
            PdfFont font,
            string targetOverlayFieldName)
        {
            float w = rect.GetWidth();
            float h = rect.GetHeight();

            var normalAp = new PdfFormXObject(new Rectangle(0, 0, w, h));
            var canvas = new PdfCanvas(normalAp, pdf);
            canvas.SaveState();
            canvas.SetFillColor(bgColor);
            canvas.SetStrokeColor(ColorConstants.WHITE);
            canvas.SetLineWidth(1.2f);
            canvas.RoundRectangle(0.6f, 0.6f, w - 1.2f, h - 1.2f, 4f);
            canvas.FillStroke();

            float fontSize = Math.Clamp(h * 0.45f, 8f, 11f);
            float tx = Math.Max(2f, (w - font.GetWidth(caption, fontSize)) / 2f);
            float ty = (h - fontSize) / 2f + 1.5f;

            canvas.BeginText();
            canvas.SetFontAndSize(font, fontSize);
            canvas.SetFillColor(ColorConstants.WHITE);
            canvas.MoveText(tx, ty);
            canvas.ShowText(caption);
            canvas.EndText();
            canvas.RestoreState();
            canvas.Release();
            normalAp.MakeIndirect(pdf);

            var widget = new PdfWidgetAnnotation(rect);
            var dict = widget.GetPdfObject();
            dict.MakeIndirect(pdf);

            dict.Put(PdfName.FT, PdfName.Btn);
            dict.Put(PdfName.T, new PdfString(fieldName));
            dict.Put(PdfName.Ff, new PdfNumber(65536)); // PushButton
            dict.Put(PdfName.F, new PdfNumber(4));      // Visible + Print
            dict.Put(PdfName.H, PdfName.P);             // Push feedback
            dict.Put(PdfName.P, page.GetPdfObject().GetIndirectReference());

            var mk = new PdfDictionary();
            mk.Put(PdfName.CA, new PdfString(caption));
            dict.Put(PdfName.MK, mk);

            var ap = new PdfDictionary();
            ap.Put(PdfName.N, normalAp.GetPdfObject().GetIndirectReference());
            dict.Put(PdfName.AP, ap);

            string js =
                $"var f = this.getField(\"{targetOverlayFieldName}\"); " +
                "if (f) { f.display = (f.display == display.hidden) ? display.visible : display.hidden; }";

            var jsAction = PdfAction.CreateJavaScript(js);
            jsAction.GetPdfObject().MakeIndirect(pdf);

            var aa = new PdfDictionary();
            aa.Put(PdfName.U, jsAction.GetPdfObject().GetIndirectReference()); // MouseUp trigger
            dict.Put(PdfName.AA, aa);

            page.AddAnnotation(widget);
            acroFields.Add(dict.GetIndirectReference());
        }

        private async Task<byte[]> ConvertHtmlToPdfBytesAsync(string html, PageSize pageSize, string tempDir, string? baseUri)
        {
            var converterProperties = new ConverterProperties();
            converterProperties.SetFontProvider(await BuildFontProviderAsync(html, tempDir));
            converterProperties.SetCreateAcroForm(false);
            if (!string.IsNullOrWhiteSpace(baseUri)) converterProperties.SetBaseUri(baseUri);

            using var ms = new MemoryStream();
            using (var writer = new PdfWriter(ms))
            using (var pdf = new PdfDocument(writer))
            {
                pdf.SetDefaultPageSize(pageSize);
                HtmlConverter.ConvertToPdf(html, pdf, converterProperties);
            }
            return ms.ToArray();
        }

        private static bool HasClassInHtml(string html, string className) =>
            Regex.IsMatch(html, $@"\bclass\s*=\s*[""'][^""']*\b{Regex.Escape(className)}\b[^""']*[""']", RegexOptions.IgnoreCase);

        private List<ToggleButtonSpec> ExtractAnswerToggleButtons(string html, float pageHeightPt, float pxToPt)
        {
            var buttons = new List<ToggleButtonSpec>();
            foreach (Match m in Regex.Matches(html, @"<img\b[^>]*\bclass=['""][^'""]*\bredbtn\b[^'""]*['""][^>]*>", RegexOptions.IgnoreCase))
            {
                var tag = m.Value;
                var lMatch = Regex.Match(tag, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase);
                var tMatch = Regex.Match(tag, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase);
                if (!lMatch.Success || !tMatch.Success) continue;
                if (!TryParseFloat(lMatch.Groups[1].Value, out float leftPx) || !TryParseFloat(tMatch.Groups[1].Value, out float topPx)) continue;

                float widthPx = 28f, heightPx = 28f;
                var wMatch = Regex.Match(tag, @"\bwidth\s*(?:=|:)\s*[""']?([\d\.]+)(?:px)?", RegexOptions.IgnoreCase);
                var hMatch = Regex.Match(tag, @"\bheight\s*(?:=|:)\s*[""']?([\d\.]+)(?:px)?", RegexOptions.IgnoreCase);
                if (wMatch.Success && TryParseFloat(wMatch.Groups[1].Value, out float w) && w > 0) widthPx = w;
                if (hMatch.Success && TryParseFloat(hMatch.Groups[1].Value, out float h) && h > 0) heightPx = h;

                buttons.Add(new ToggleButtonSpec
                {
                    X = leftPx * pxToPt,
                    Y = pageHeightPt - ((topPx + heightPx) * pxToPt),
                    Width = Math.Max(16f, widthPx * pxToPt),
                    Height = Math.Max(16f, heightPx * pxToPt)
                });
            }
            return buttons;
        }

        private async Task<List<ResourceLinkSpec>> ExtractResourceLinksAsync(string stepFilePath, string html, float pageHeightPt, float pxToPt)
        {
            var links = new List<ResourceLinkSpec>();
            var dataXmlPath = Path.Combine(Path.GetDirectoryName(stepFilePath) ?? "", Path.GetFileNameWithoutExtension(stepFilePath) + "_data.xml");

            if (File.Exists(dataXmlPath))
            {
                try
                {
                    var raw = await File.ReadAllTextAsync(dataXmlPath);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var doc = new XmlDocument();
                        doc.LoadXml(raw);
                        var items = doc.DocumentElement?.SelectNodes("//links/array/item") ?? doc.DocumentElement?.SelectNodes("//links//item");
                        if (items != null)
                        {
                            foreach (XmlNode item in items)
                            {
                                var url = NormalizeWebUrl(DecodeUrl(FirstNonEmpty(item,
                                    "teacherwebpath", "studentwebpath", "teacheriospath", "studentiospath",
                                    "teacherandroidpath", "studentandroidpath", "teacherpcpath", "studentpcpath",
                                    "teachermacpath", "studentmacpath", "path")));
                                if (!IsOpenableWebUrl(url)) continue;

                                if (!TryParseFloat(item.SelectSingleNode("x")?.InnerText ?? "", out float xPx) ||
                                    !TryParseFloat(item.SelectSingleNode("y")?.InnerText ?? "", out float yPx))
                                    continue;

                                links.Add(new ResourceLinkSpec
                                {
                                    Url = url,
                                    Description = DecodeUrl(item.SelectSingleNode("desc")?.InnerText ?? ""),
                                    X = xPx * pxToPt,
                                    Y = pageHeightPt - ((yPx + 28f) * pxToPt),
                                    Width = 28f * pxToPt,
                                    Height = 28f * pxToPt
                                });
                            }
                        }
                    }
                }
                catch { }
            }

            foreach (Match m in Regex.Matches(html, @"<img\b[^>]*\bclass=['""][^'""]*\bresbtn\b[^'""]*['""][^>]*>", RegexOptions.IgnoreCase))
            {
                var tag = m.Value;
                var urlMatch = Regex.Match(tag, @"\bdata-url=['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
                if (!urlMatch.Success) continue;

                var url = NormalizeWebUrl(System.Net.WebUtility.HtmlDecode(urlMatch.Groups[1].Value));
                if (!IsOpenableWebUrl(url)) continue;

                float leftPx = 0f, topPx = 0f;
                if (Regex.Match(tag, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } l) TryParseFloat(l.Groups[1].Value, out leftPx);
                if (Regex.Match(tag, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } t) TryParseFloat(t.Groups[1].Value, out topPx);
                var descMatch = Regex.Match(tag, @"\bdata-desc=['""]([^'""]*)['""]", RegexOptions.IgnoreCase);

                links.Add(new ResourceLinkSpec
                {
                    Url = url,
                    Description = descMatch.Success ? System.Net.WebUtility.HtmlDecode(descMatch.Groups[1].Value) : "",
                    X = leftPx * pxToPt,
                    Y = pageHeightPt - ((topPx + 28f) * pxToPt),
                    Width = 28f * pxToPt,
                    Height = 28f * pxToPt
                });
            }
            return links;
        }

        private List<ResourceLinkSpec> ExtractHtmlWebLinks(string html, float pageHeightPt, float pxToPt)
        {
            var links = new List<ResourceLinkSpec>();
            foreach (Match m in Regex.Matches(html, @"<a\b[^>]*\bhref=['""]((?:https?://|www\.)[^'""]+)['""][^>]*style=['""]([^'""]*)['""][^>]*>", RegexOptions.IgnoreCase))
            {
                var url = NormalizeWebUrl(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value));
                if (!IsOpenableWebUrl(url)) continue;

                var style = m.Groups[2].Value;
                float leftPx = 0f, topPx = 0f, wPx = 120f, hPx = 24f;
                if (Regex.Match(style, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } l) TryParseFloat(l.Groups[1].Value, out leftPx);
                if (Regex.Match(style, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } t) TryParseFloat(t.Groups[1].Value, out topPx);
                if (Regex.Match(style, @"\bwidth\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } w) TryParseFloat(w.Groups[1].Value, out wPx);
                if (Regex.Match(style, @"\bheight\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } h) TryParseFloat(h.Groups[1].Value, out hPx);

                links.Add(new ResourceLinkSpec
                {
                    Url = url,
                    X = leftPx * pxToPt,
                    Y = pageHeightPt - ((topPx + hPx) * pxToPt),
                    Width = Math.Max(12f, wPx * pxToPt),
                    Height = Math.Max(12f, hPx * pxToPt)
                });
            }
            return links;
        }

        private List<InternalJumpSpec> ExtractInternalSplitPaneJumps(string html, float pageHeightPt, float pxToPt)
        {
            var jumps = new List<InternalJumpSpec>();
            try
            {
                foreach (Match m in Regex.Matches(html, @"<splitpane\b(?<attrs>[^>]*)>(?<inner>[\s\S]*?)</splitpane>", RegexOptions.IgnoreCase))
                {
                    string attrs = m.Groups["attrs"].Value;
                    string inner = m.Groups["inner"].Value;

                    var stepMatch = Regex.Match(inner, @"BY_SplitPane(?:Step|Page)(?:Num)?[^>]*>(\d+)<", RegexOptions.IgnoreCase);
                    if (!stepMatch.Success || !int.TryParse(stepMatch.Groups[1].Value.Trim(), out int stepNum)) continue;

                    var sectionMatch = Regex.Match(inner, @"BY_SplitPaneSection(?:Num)?[^>]*>([^<]+)<", RegexOptions.IgnoreCase);
                    int targetIdx = _bookService.FindPageIndex(sectionMatch.Success ? sectionMatch.Groups[1].Value.Trim() : "", stepNum);
                    if (targetIdx < 0) continue;

                    float leftPx = 0f, topPx = 0f, wPx = 32f, hPx = 32f;
                    var imgMatch = Regex.Match(inner, @"<img\b[^>]*style=['""]([^'""]*)['""]", RegexOptions.IgnoreCase);
                    string styleSource = imgMatch.Success ? imgMatch.Groups[1].Value : attrs;

                    if (Regex.Match(styleSource, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } l) TryParseFloat(l.Groups[1].Value, out leftPx);
                    if (Regex.Match(styleSource, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } t) TryParseFloat(t.Groups[1].Value, out topPx);
                    if (Regex.Match(styleSource, @"\bwidth\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } w) TryParseFloat(w.Groups[1].Value, out wPx);
                    if (Regex.Match(styleSource, @"\bheight\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } h) TryParseFloat(h.Groups[1].Value, out hPx);

                    jumps.Add(new InternalJumpSpec
                    {
                        TargetPageIndex = targetIdx,
                        Description = $"Go to step {stepNum}",
                        X = leftPx * pxToPt,
                        Y = pageHeightPt - ((topPx + hPx) * pxToPt),
                        Width = Math.Max(16f, wPx * pxToPt),
                        Height = Math.Max(16f, hPx * pxToPt)
                    });
                }
            }
            catch { }
            return jumps;
        }

        private static void AddWebLinkAnnotationsToPage(PdfPage page, List<ResourceLinkSpec> links)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in links)
            {
                if (!IsOpenableWebUrl(link.Url)) continue;
                var rect = new Rectangle(link.X, link.Y, link.Width, link.Height);
                if (!seen.Add($"{link.Url}|{rect.GetX():0.#}|{rect.GetY():0.#}")) continue;

                var annot = new PdfLinkAnnotation(rect);
                annot.SetAction(PdfAction.CreateURI(link.Url));
                annot.SetHighlightMode(PdfAnnotation.HIGHLIGHT_INVERT);
                annot.SetBorder(new PdfArray(new float[] { 0, 0, 0 }));
                if (!string.IsNullOrWhiteSpace(link.Description)) annot.SetContents(link.Description);
                page.AddAnnotation(annot);
            }
        }

        private static void AddInternalJumpAnnotationsToPage(PdfDocument stampedPdf, PdfPage page, List<InternalJumpSpec> jumps, List<int> pageStartNumbers)
        {
            int totalMerged = stampedPdf.GetNumberOfPages();
            foreach (var jump in jumps)
            {
                if (jump.TargetPageIndex < 0 || jump.TargetPageIndex >= pageStartNumbers.Count) continue;
                int targetPdfPageNum = pageStartNumbers[jump.TargetPageIndex];
                if (targetPdfPageNum < 1 || targetPdfPageNum > totalMerged) continue;

                var targetPage = stampedPdf.GetPage(targetPdfPageNum);
                if (targetPage == null) continue;

                var annot = new PdfLinkAnnotation(new Rectangle(jump.X, jump.Y, jump.Width, jump.Height));
                annot.SetAction(PdfAction.CreateGoTo(PdfExplicitDestination.CreateFit(targetPage)));
                annot.SetHighlightMode(PdfAnnotation.HIGHLIGHT_INVERT);
                annot.SetBorder(new PdfArray(new float[] { 0, 0, 0 }));
                if (!string.IsNullOrWhiteSpace(jump.Description)) annot.SetContents(jump.Description);
                page.AddAnnotation(annot);
            }
        }

        private static void AddBookmarks(PdfDocument stampedPdf, List<RenderedPageData> renderedPages, List<int> pageStartNumbers)
        {
            try
            {
                var rootOutline = stampedPdf.GetOutlines(false);
                if (rootOutline == null) return;
                int totalMerged = stampedPdf.GetNumberOfPages();

                for (int i = 0; i < renderedPages.Count; i++)
                {
                    int pageNum = pageStartNumbers[i];
                    if (pageNum < 1 || pageNum > totalMerged) continue;
                    var targetPage = stampedPdf.GetPage(pageNum);
                    if (targetPage == null) continue;

                    var file = renderedPages[i].FilePath ?? "";
                    var section = Path.GetFileName(Path.GetDirectoryName(file) ?? "");
                    var step = Path.GetFileNameWithoutExtension(file);
                    var title = string.IsNullOrWhiteSpace(section) ? step : $"{section} - {step}";
                    if (string.IsNullOrWhiteSpace(title)) title = $"Page {pageNum}";

                    var outline = rootOutline.AddOutline(title);
                    outline.AddDestination(PdfExplicitDestination.CreateFit(targetPage));
                }
            }
            catch { }
        }

        private static string NormalizeWebUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            var trimmed = url.Trim();
            return trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + trimmed : trimmed;
        }

        private static bool IsOpenableWebUrl(string url) =>
            !string.IsNullOrWhiteSpace(url) &&
            Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        private static string DecodeUrl(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            try
            {
                var s = Regex.Replace(raw, @"%u([0-9A-Fa-f]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
                return Uri.UnescapeDataString(Uri.UnescapeDataString(s)).Trim();
            }
            catch { return raw.Trim(); }
        }

        private static string FirstNonEmpty(XmlNode item, params string[] names)
        {
            foreach (var n in names)
            {
                var v = item.SelectSingleNode(n)?.InnerText;
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            }
            return "";
        }

        private (float widthPx, float heightPx) ExtractPageDimensions(string html)
        {
            float widthPx = 1024f, heightPx = 1344f;
            var rezTagMatch = Regex.Match(html, @"<[^>]*\bid\s*=\s*[""']rez[""'][^>]*>", RegexOptions.IgnoreCase);
            if (rezTagMatch.Success)
            {
                var wMatch = Regex.Match(rezTagMatch.Value, @"\bwidth\s*:\s*([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
                var hMatch = Regex.Match(rezTagMatch.Value, @"\bheight\s*:\s*([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
                if (wMatch.Success && TryParseFloat(wMatch.Groups[1].Value, out float w) && w > 0) widthPx = w;
                if (hMatch.Success && TryParseFloat(hMatch.Groups[1].Value, out float h) && h > 0) heightPx = h;
            }
            return (widthPx, heightPx);
        }

        private static string SanitizeUris(string html)
        {
            html = Regex.Replace(html, @"\bsrc\s*=\s*([""'])\s*\1", @"src=""about:blank""", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"url\(\s*([""']?)\s*\1\s*\)", "none", RegexOptions.IgnoreCase);
            return html;
        }

        private List<SvgOverlay> ExtractSvgAnswerOverlays(string html, float pageHeight, float pxToPt)
        {
            var list = new List<SvgOverlay>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var svgRegex = new Regex(@"<svg\b(?<tag>[^>]*\bclass=[""'][^""']*\btbred\b[^""']*[""'][^>]*)>(?<content>[\s\S]*?)</svg>", RegexOptions.IgnoreCase);

            foreach (Match sm in svgRegex.Matches(html))
            {
                string tag = sm.Groups["tag"].Value;
                string content = sm.Groups["content"].Value;
                float leftPx = 0f, topPx = 0f, widthPx = 82f, heightPx = 32f;

                if (Regex.Match(tag, @"(?:^|[;""'\s])left\s*:\s*(-?[\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase) is { Success: true } lm && TryParseFloat(lm.Groups[1].Value, out float pl)) leftPx = pl;
                if (Regex.Match(tag, @"(?:^|[;""'\s])top\s*:\s*(-?[\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase) is { Success: true } tm && TryParseFloat(tm.Groups[1].Value, out float pt)) topPx = pt;
                if (Regex.Match(tag, @"\bwidth\s*(?:=|:)\s*[""']?([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase) is { Success: true } wm && TryParseFloat(wm.Groups[1].Value, out float pw) && pw > 0) widthPx = pw;
                if (Regex.Match(tag, @"\bheight\s*(?:=|:)\s*[""']?([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase) is { Success: true } hm && TryParseFloat(hm.Groups[1].Value, out float ph) && ph > 0) heightPx = ph;

                var tr = Regex.Match(tag, @"transform\s*:\s*translate\(\s*(-?[\d\.]+)(?:px)?(?:\s*,\s*(-?[\d\.]+)(?:px)?)?\s*\)", RegexOptions.IgnoreCase);
                if (tr.Success)
                {
                    if (TryParseFloat(tr.Groups[1].Value, out float tx)) leftPx += tx;
                    if (tr.Groups[2].Success && TryParseFloat(tr.Groups[2].Value, out float ty)) topPx += ty;
                }

                float x = leftPx * pxToPt, y = pageHeight - ((topPx + heightPx) * pxToPt), w = widthPx * pxToPt, h = heightPx * pxToPt;
                float vbW = widthPx, vbH = heightPx;

                var vb = Regex.Match(tag, @"\bviewBox=[""']\s*(-?[\d\.]+)[,\s]+(-?[\d\.]+)[,\s]+([\d\.]+)[,\s]+([\d\.]+)\s*[""']", RegexOptions.IgnoreCase);
                if (vb.Success && TryParseFloat(vb.Groups[3].Value, out float pvw) && pvw > 0 && TryParseFloat(vb.Groups[4].Value, out float pvh) && pvh > 0)
                {
                    vbW = pvw; vbH = pvh;
                }

                foreach (var d in ExtractAllShapePaths(content))
                {
                    if (!seen.Add($"{leftPx:0.##}|{topPx:0.##}|{widthPx:0.##}|{heightPx:0.##}|{d}")) continue;
                    list.Add(new SvgOverlay { PathD = d, X = x, Y = y, W = w, H = h, ScaleX = w / vbW, ScaleY = h / vbH });
                }
            }
            return list;
        }

        private static IEnumerable<string> ExtractAllShapePaths(string svgContent)
        {
            foreach (Match m in Regex.Matches(svgContent, @"<path\b[^>]*\bd=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
                yield return m.Groups[1].Value;

            foreach (Match m in Regex.Matches(svgContent, @"<line\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var a = m.Groups[1].Value;
                if (TryGetAttr(a, "x1", out float x1) && TryGetAttr(a, "y1", out float y1) && TryGetAttr(a, "x2", out float x2) && TryGetAttr(a, "y2", out float y2))
                    yield return $"M {F(x1)} {F(y1)} L {F(x2)} {F(y2)}";
            }

            foreach (Match m in Regex.Matches(svgContent, @"<circle\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var a = m.Groups[1].Value;
                TryGetAttr(a, "cx", out float cx); TryGetAttr(a, "cy", out float cy);
                if (TryGetAttr(a, "r", out float r) && r > 0) yield return EllipseToPath(cx, cy, r, r);
            }

            foreach (Match m in Regex.Matches(svgContent, @"<ellipse\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var a = m.Groups[1].Value;
                TryGetAttr(a, "cx", out float cx); TryGetAttr(a, "cy", out float cy);
                if (TryGetAttr(a, "rx", out float rx) && TryGetAttr(a, "ry", out float ry) && rx > 0 && ry > 0) yield return EllipseToPath(cx, cy, rx, ry);
            }

            foreach (Match m in Regex.Matches(svgContent, @"<rect\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var a = m.Groups[1].Value;
                TryGetAttr(a, "x", out float rx); TryGetAttr(a, "y", out float ry);
                if (TryGetAttr(a, "width", out float rw) && TryGetAttr(a, "height", out float rh))
                    yield return $"M {F(rx)} {F(ry)} L {F(rx + rw)} {F(ry)} L {F(rx + rw)} {F(ry + rh)} L {F(rx)} {F(ry + rh)} Z";
            }

            foreach (Match m in Regex.Matches(svgContent, @"<(polygon|polyline)\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                bool closed = m.Groups[1].Value.Equals("polygon", StringComparison.OrdinalIgnoreCase);
                var pts = Regex.Match(m.Groups[2].Value, @"\bpoints=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (!pts.Success) continue;
                var nums = Regex.Matches(pts.Groups[1].Value, @"-?\d*\.?\d+");
                if (nums.Count < 4) continue;
                var sb = new StringBuilder();
                for (int i = 0; i + 1 < nums.Count; i += 2)
                    sb.Append(i == 0 ? "M " : "L ").Append(nums[i].Value).Append(' ').Append(nums[i + 1].Value).Append(' ');
                if (closed) sb.Append('Z');
                yield return sb.ToString();
            }
        }

        private static string EllipseToPath(float cx, float cy, float rx, float ry)
        {
            const float k = 0.55228475f;
            float ox = rx * k, oy = ry * k;
            return $"M {F(cx - rx)} {F(cy)} C {F(cx - rx)} {F(cy - oy)}, {F(cx - ox)} {F(cy - ry)}, {F(cx)} {F(cy - ry)} " +
                   $"C {F(cx + ox)} {F(cy - ry)}, {F(cx + rx)} {F(cy - oy)}, {F(cx + rx)} {F(cy)} " +
                   $"C {F(cx + rx)} {F(cy + oy)}, {F(cx + ox)} {F(cy + ry)}, {F(cx)} {F(cy + ry)} " +
                   $"C {F(cx - ox)} {F(cy + ry)}, {F(cx - rx)} {F(cy + oy)}, {F(cx - rx)} {F(cy)} Z";
        }

        private static bool TryGetAttr(string attrs, string name, out float value)
        {
            value = 0f;
            var match = Regex.Match(attrs, $@"\b{Regex.Escape(name)}=[""'](-?[\d\.]+)[""']", RegexOptions.IgnoreCase);
            return match.Success && float.TryParse(match.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }

        private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private void DrawSvgPath(PdfCanvas canvas, SvgOverlay shape)
        {
            try
            {
                var matches = Regex.Matches(shape.PathD, @"([a-zA-Z])|([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)");
                float curX = 0f, curY = 0f, startX = 0f, startY = 0f;
                float? lastCX = null, lastCY = null, lastQX = null, lastQY = null;
                bool startNew = true;

                float ToX(float sx) => shape.X + sx * shape.ScaleX;
                float ToY(float sy) => shape.Y + shape.H - (sy * shape.ScaleY);

                int i = 0;
                char cmd = '\0';
                while (i < matches.Count)
                {
                    string tok = matches[i].Value;
                    if (tok.Length == 1 && char.IsLetter(tok[0]))
                    {
                        cmd = tok[0]; i++;
                        if (char.ToUpperInvariant(cmd) == 'Z')
                        {
                            canvas.ClosePath();
                            curX = startX; curY = startY; startNew = true;
                            lastCX = lastCY = lastQX = lastQY = null; cmd = '\0';
                        }
                        continue;
                    }
                    if (cmd == '\0') { i++; continue; }

                    bool rel = char.IsLower(cmd);
                    char u = char.ToUpperInvariant(cmd);

                    if (u == 'H')
                    {
                        if (!TryParseFloat(matches[i++].Value, out float x)) break;
                        curX = rel ? curX + x : x;
                        canvas.LineTo(ToX(curX), ToY(curY));
                        lastCX = lastCY = lastQX = lastQY = null;
                    }
                    else if (u == 'V')
                    {
                        if (!TryParseFloat(matches[i++].Value, out float y)) break;
                        curY = rel ? curY + y : y;
                        canvas.LineTo(ToX(curX), ToY(curY));
                        lastCX = lastCY = lastQX = lastQY = null;
                    }
                    else if (u == 'M' || u == 'L' || u == 'T')
                    {
                        if (i + 1 >= matches.Count || !TryParseFloat(matches[i++].Value, out float p1) || !TryParseFloat(matches[i++].Value, out float p2)) break;
                        float nx = rel ? curX + p1 : p1, ny = rel ? curY + p2 : p2;
                        if (u == 'M')
                        {
                            if (startNew) { startX = nx; startY = ny; startNew = false; }
                            canvas.MoveTo(ToX(nx), ToY(ny));
                            cmd = rel ? 'l' : 'L';
                            lastCX = lastCY = lastQX = lastQY = null;
                        }
                        else if (u == 'L')
                        {
                            canvas.LineTo(ToX(nx), ToY(ny));
                            lastCX = lastCY = lastQX = lastQY = null;
                        }
                        else
                        {
                            float cx = lastQX.HasValue ? 2 * curX - lastQX.Value : curX;
                            float cy = lastQY.HasValue ? 2 * curY - lastQY.Value : curY;
                            canvas.CurveTo(ToX(curX + 2f / 3f * (cx - curX)), ToY(curY + 2f / 3f * (cy - curY)),
                                           ToX(nx + 2f / 3f * (cx - nx)), ToY(ny + 2f / 3f * (cy - ny)), ToX(nx), ToY(ny));
                            lastQX = cx; lastQY = cy;
                        }
                        curX = nx; curY = ny;
                    }
                    else if (u == 'S' || u == 'Q')
                    {
                        if (i + 3 >= matches.Count || !TryParseFloat(matches[i++].Value, out float p1) || !TryParseFloat(matches[i++].Value, out float p2) ||
                            !TryParseFloat(matches[i++].Value, out float p3) || !TryParseFloat(matches[i++].Value, out float p4)) break;
                        float ex = rel ? curX + p3 : p3, ey = rel ? curY + p4 : p4;
                        if (u == 'S')
                        {
                            float x1 = lastCX.HasValue ? 2 * curX - lastCX.Value : curX;
                            float y1 = lastCY.HasValue ? 2 * curY - lastCY.Value : curY;
                            float x2 = rel ? curX + p1 : p1, y2 = rel ? curY + p2 : p2;
                            canvas.CurveTo(ToX(x1), ToY(y1), ToX(x2), ToY(y2), ToX(ex), ToY(ey));
                            lastCX = x2; lastCY = y2;
                        }
                        else
                        {
                            float cx = rel ? curX + p1 : p1, cy = rel ? curY + p2 : p2;
                            canvas.CurveTo(ToX(curX + 2f / 3f * (cx - curX)), ToY(curY + 2f / 3f * (cy - curY)),
                                           ToX(ex + 2f / 3f * (cx - ex)), ToY(ey + 2f / 3f * (cy - ey)), ToX(ex), ToY(ey));
                            lastQX = cx; lastQY = cy;
                        }
                        curX = ex; curY = ey;
                    }
                    else if (u == 'C')
                    {
                        if (i + 5 >= matches.Count || !TryParseFloat(matches[i++].Value, out float p1) || !TryParseFloat(matches[i++].Value, out float p2) ||
                            !TryParseFloat(matches[i++].Value, out float p3) || !TryParseFloat(matches[i++].Value, out float p4) ||
                            !TryParseFloat(matches[i++].Value, out float p5) || !TryParseFloat(matches[i++].Value, out float p6)) break;
                        float x1 = rel ? curX + p1 : p1, y1 = rel ? curY + p2 : p2;
                        float x2 = rel ? curX + p3 : p3, y2 = rel ? curY + p4 : p4;
                        float x3 = rel ? curX + p5 : p5, y3 = rel ? curY + p6 : p6;
                        canvas.CurveTo(ToX(x1), ToY(y1), ToX(x2), ToY(y2), ToX(x3), ToY(y3));
                        lastCX = x2; lastCY = y2; curX = x3; curY = y3;
                    }
                    else if (u == 'A')
                    {
                        if (i + 6 >= matches.Count || !TryParseFloat(matches[i++].Value, out float rx) || !TryParseFloat(matches[i++].Value, out float ry) ||
                            !TryParseFloat(matches[i++].Value, out float rot) || !TryParseFloat(matches[i++].Value, out float la) ||
                            !TryParseFloat(matches[i++].Value, out float sw) || !TryParseFloat(matches[i++].Value, out float x) ||
                            !TryParseFloat(matches[i++].Value, out float y)) break;
                        float ex = rel ? curX + x : x, ey = rel ? curY + y : y;
                        foreach (var (c1x, c1y, c2x, c2y, px, py) in ArcToCubics(curX, curY, rx, ry, rot, la != 0f, sw != 0f, ex, ey))
                            canvas.CurveTo(ToX(c1x), ToY(c1y), ToX(c2x), ToY(c2y), ToX(px), ToY(py));
                        curX = ex; curY = ey; lastCX = lastCY = lastQX = lastQY = null;
                    }
                    else { i++; }
                }
            }
            catch { }
        }

        private static IEnumerable<(float, float, float, float, float, float)> ArcToCubics(
            float x1, float y1, float rx, float ry, float phiDeg, bool largeArc, bool sweep, float x2, float y2)
        {
            if (Math.Abs(x1 - x2) < 1e-5f && Math.Abs(y1 - y2) < 1e-5f) yield break;
            rx = Math.Abs(rx); ry = Math.Abs(ry);
            if (rx < 1e-5f || ry < 1e-5f) { yield return (x1, y1, x2, y2, x2, y2); yield break; }

            double phi = phiDeg * Math.PI / 180.0, cosP = Math.Cos(phi), sinP = Math.Sin(phi);
            double dx2 = (x1 - x2) / 2.0, dy2 = (y1 - y2) / 2.0;
            double x1p = cosP * dx2 + sinP * dy2, y1p = -sinP * dx2 + cosP * dy2;

            double rxSq = rx * rx, rySq = ry * ry, x1pSq = x1p * x1p, y1pSq = y1p * y1p;
            double lam = x1pSq / rxSq + y1pSq / rySq;
            if (lam > 1.0) { double s = Math.Sqrt(lam); rx *= (float)s; ry *= (float)s; rxSq = rx * rx; rySq = ry * ry; }

            double num = Math.Max(0.0, rxSq * rySq - rxSq * y1pSq - rySq * x1pSq);
            double den = rxSq * y1pSq + rySq * x1pSq;
            double fac = Math.Sqrt(num / den) * (largeArc == sweep ? -1.0 : 1.0);
            double cxp = fac * (rx * y1p / ry), cyp = fac * (-ry * x1p / rx);
            double cx = cosP * cxp - sinP * cyp + (x1 + x2) / 2.0, cy = sinP * cxp + cosP * cyp + (y1 + y2) / 2.0;

            static double Ang(double ux, double uy, double vx, double vy)
            {
                double len = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
                double a = Math.Acos(Math.Clamp((ux * vx + uy * vy) / Math.Max(len, 1e-9), -1.0, 1.0));
                return (ux * vy - uy * vx < 0) ? -a : a;
            }

            double ux = (x1p - cxp) / rx, uy = (y1p - cyp) / ry, vx = (-x1p - cxp) / rx, vy = (-y1p - cyp) / ry;
            double t1 = Ang(1, 0, ux, uy), dt = Ang(ux, uy, vx, vy);
            if (!sweep && dt > 0) dt -= 2 * Math.PI;
            if (sweep && dt < 0) dt += 2 * Math.PI;

            int segs = Math.Max(1, (int)Math.Ceiling(Math.Abs(dt) / (Math.PI / 2.0)));
            double step = dt / segs, cur = t1;
            for (int s = 0; s < segs; s++)
            {
                double next = cur + step, a = 4.0 / 3.0 * Math.Tan((next - cur) / 4.0);
                double s1 = Math.Sin(cur), c1 = Math.Cos(cur), s2 = Math.Sin(next), c2 = Math.Cos(next);
                double p1x = c1 - a * s1, p1y = s1 + a * c1, p2x = c2 + a * s2, p2y = s2 - a * c2;
                double MX(double ex, double ey) => cx + cosP * rx * ex - sinP * ry * ey;
                double MY(double ex, double ey) => cy + sinP * rx * ex + cosP * ry * ey;
                yield return ((float)MX(p1x, p1y), (float)MY(p1x, p1y), (float)MX(p2x, p2y), (float)MY(p2x, p2y), (float)MX(c2, s2), (float)MY(c2, s2));
                cur = next;
            }
        }

        private static bool TryParseFloat(string s, out float result) =>
            float.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out result);

        private async Task<FontProvider> BuildFontProviderAsync(string html, string tempDir)
        {
            var provider = new DefaultFontProvider(false, false, false);
            if (_extractedFontPath != null && File.Exists(_extractedFontPath))
            {
                try { provider.AddFont(_extractedFontPath); return provider; } catch { }
            }

            foreach (Match fontFace in Regex.Matches(html, @"@font-face\s*\{[^}]*\}", RegexOptions.IgnoreCase))
            {
                var b64 = Regex.Match(fontFace.Value, @"base64,([^""']+)\)", RegexOptions.IgnoreCase);
                if (!b64.Success) continue;
                try
                {
                    _extractedFontPath = Path.Combine(tempDir, "book_font.ttf");
                    await File.WriteAllBytesAsync(_extractedFontPath, Convert.FromBase64String(b64.Groups[1].Value));
                    provider.AddFont(_extractedFontPath);
                    return provider;
                }
                catch { }
            }
            return new DefaultFontProvider(true, true, true);
        }

        private static string InjectBasePdfCss(string html, float widthPx, float heightPx, float pxToPt)
        {
            string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

            var css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {wPt}pt !important; height: {hPt}pt !important; overflow: visible !important; background: #fff !important; }}
    .page-container {{ position: relative !important; width: {wPt}pt !important; height: {hPt}pt !important; transform: scale(1) !important; transform-origin: top left !important; margin: 0 !important; }}
    img {{ max-width: 100% !important; height: auto !important; }}
    .hideBtn, img.hideBtn, img.redbtn, img.hsgbtn, img.has2btn, svg.tbred, .tbred, .tbnote, pane.redAnswer {{ display: none !important; visibility: hidden !important; }}
</style>";

            return html.Contains("<head>", StringComparison.OrdinalIgnoreCase)
                ? Regex.Replace(html, "<head>", "<head>" + css, RegexOptions.IgnoreCase)
                : css + html;
        }

        private static string InjectOverlayPdfCss(string html, float widthPx, float heightPx, float pxToPt, bool isNotes)
        {
            string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string target = isNotes ? ".tbnote" : ".tbred";
            string hideExtra = isNotes ? "svg.tbred, .tbred, " : ".tbnote, ";

            var css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body, #rez, .page-container {{
        margin: 0 !important; padding: 0 !important; width: {wPt}pt !important; height: {hPt}pt !important;
        overflow: visible !important; background: transparent !important; background-image: none !important;
    }}
    .page-container {{ position: relative !important; transform: scale(1) !important; transform-origin: top left !important; }}
    body * {{ visibility: hidden !important; background-image: none !important; }}
    {hideExtra}.hideBtn, img.hideBtn, img.redbtn, img.hsgbtn, img.has2btn {{ display: none !important; visibility: hidden !important; }}
    pane.redAnswer {{ display: block !important; }}
    {target} {{ display: block !important; visibility: visible !important; color: #E40477 !important; }}
    {target} * {{ visibility: visible !important; color: #E40477 !important; }}
</style>";

            return html.Contains("<head>", StringComparison.OrdinalIgnoreCase)
                ? Regex.Replace(html, "<head>", "<head>" + css, RegexOptions.IgnoreCase)
                : css + html;
        }

        private async Task<string> ExtractBase64ImagesAsync(string html, string tempDir, int pageIndex)
        {
            foreach (Match match in Regex.Matches(html, @"src=""(data:image/([^;]+);base64,([^""]+))""", RegexOptions.IgnoreCase))
            {
                var filePath = Path.Combine(tempDir, $"img_{pageIndex}_{Guid.NewGuid():N}.{match.Groups[2].Value}");
                try
                {
                    await File.WriteAllBytesAsync(filePath, Convert.FromBase64String(match.Groups[3].Value));
                    html = html.Replace(match.Groups[1].Value, new Uri(filePath).AbsoluteUri);
                }
                catch { }
            }
            return html;
        }
    }
}
