using iText.Html2pdf;
using iText.Html2pdf.Resolver.Font;
using iText.Kernel.Colors;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Action;
using iText.Kernel.Pdf.Annot;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Layer;
using iText.Kernel.Pdf.Navigation;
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

namespace BookViewer.Services
{
    public class PdfExportService
    {
        private readonly BookService _bookService;

        public event EventHandler<int>? OnProgress;
        public event EventHandler<string>? OnComplete;
        public event EventHandler<string>? OnError;

        private string? _extractedFontPath;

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
                if (_bookService == null)
                {
                    OnError?.Invoke(this, "BookService is not initialized.");
                    return;
                }

                var pageFiles = _bookService.PageFiles;
                var totalPages = pageFiles?.Count ?? 0;
                if (totalPages == 0 || pageFiles == null)
                {
                    OnError?.Invoke(this, "No pages to export.");
                    return;
                }

                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    OnError?.Invoke(this, "Invalid output path.");
                    return;
                }

                var outDir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrWhiteSpace(outDir))
                    Directory.CreateDirectory(outDir);

                Directory.CreateDirectory(tempDir);

                const float pxToPt = 0.75f;
                var renderedPages = new List<RenderedPageData>(totalPages);
                bool wantAnswersLayer = includeAnswers || includeStudentAnswers;

                // 1. Render base page + separate transparent overlay PDFs per page
                for (int i = 0; i < totalPages; i++)
                {
                    stage = $"page {i + 1}: render html";
                    OnProgress?.Invoke(this, (int)((i / (double)totalPages) * 80));

                    var filePath = pageFiles[i];
                    if (string.IsNullOrWhiteSpace(filePath))
                        continue;

                    string rawHtml = await _bookService.BuildPageHtmlForRenderAsync(
                        filePath, includeAnswers, includeTeacherNotes, includeStudentAnswers) ?? "";

                    var (htmlWidthPx, htmlHeightPx) = ExtractPageDimensions(rawHtml);
                    var pageSize = new PageSize(htmlWidthPx * pxToPt, htmlHeightPx * pxToPt);

                    stage = $"page {i + 1}: extract interactivity";
                    var resourceLinks = await ExtractResourceLinksAsync(filePath, rawHtml, pageSize.GetHeight(), pxToPt);
                    var htmlWebLinks = ExtractHtmlWebLinks(rawHtml, pageSize.GetHeight(), pxToPt);
                    var allWebLinks = resourceLinks.Concat(htmlWebLinks).ToList();
                    var internalJumps = ExtractInternalSplitPaneJumps(rawHtml, pageSize.GetHeight(), pxToPt);
                    var toggleButtons = wantAnswersLayer
                        ? ExtractAnswerToggleButtons(rawHtml, pageSize.GetHeight(), pxToPt)
                        : new List<ToggleButtonSpec>();

                    stage = $"page {i + 1}: extract svgs";
                    var svgs = includeAnswers
                        ? ExtractAnswerPositions(rawHtml, pageSize.GetHeight(), pxToPt).Svgs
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

                    // Pass A: Clean base workbook page (answers & teacher notes hidden)
                    stage = $"page {i + 1}: html2pdf base";
                    string baseHtml = InjectBasePdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt, keepRedButtons: wantAnswersLayer);
                    byte[] baseBytes = await ConvertHtmlToPdfBytesAsync(baseHtml, pageSize, tempDir, baseUri);

                    // Pass B: Transparent overlay for Student Answers (div.tbred)
                    byte[]? answersOverlayBytes = null;
                    if (includeStudentAnswers && HasClassInHtml(sharedHtml, "tbred"))
                    {
                        stage = $"page {i + 1}: html2pdf answers layer";
                        string ansHtml = InjectOverlayPdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt, targetClass: "tbred");
                        answersOverlayBytes = await ConvertHtmlToPdfBytesAsync(ansHtml, pageSize, tempDir, baseUri);
                    }

                    // Pass C: Transparent overlay for Teacher Notes (div.tbnote)
                    byte[]? notesOverlayBytes = null;
                    if (includeTeacherNotes && HasClassInHtml(sharedHtml, "tbnote"))
                    {
                        stage = $"page {i + 1}: html2pdf teacher notes layer";
                        string notesHtml = InjectOverlayPdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt, targetClass: "tbnote");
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

                if (renderedPages.Count == 0)
                {
                    OnError?.Invoke(this, "No valid pages were rendered.");
                    return;
                }

                // 2. Merge all clean base pages into memory first (PdfMerger flushes pages as it writes)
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
                            int startPage = mergedPdf.GetNumberOfPages() + 1;
                            pageStartNumbers.Add(startPage);

                            using var ms = new MemoryStream(renderedPages[i].BasePdfBytes);
                            using var reader = new PdfReader(ms);
                            using var sourcePdf = new PdfDocument(reader);
                            int srcPages = sourcePdf.GetNumberOfPages();
                            if (srcPages > 0)
                            {
                                merger.Merge(sourcePdf, 1, srcPages);
                            }
                        }
                    }
                    mergedBytes = mergedMs.ToArray();
                }

                // 3. Re-open merged PDF in stamping mode (all pages stay live & unflushed)
                //    to stamp OCG layers, clickable toggle buttons, web links, internal jumps, and bookmarks.
                OnProgress?.Invoke(this, 92);
                stage = "stamp interactive layers";
                using (var readMs = new MemoryStream(mergedBytes))
                using (var reader = new PdfReader(readMs))
                using (var outWriter = new PdfWriter(outputPath))
                using (var stampedPdf = new PdfDocument(reader, outWriter))
                {
                    bool hasAnyAnswers = renderedPages.Any(p => p.AnswersOverlayBytes != null || p.Svgs.Count > 0);
                    bool hasAnyNotes = renderedPages.Any(p => p.TeacherNotesOverlayBytes != null);

                    // SetOn(true) = visible on open (can be toggled off in Layers panel or via buttons).
                    // Change to SetOn(false) if you want Answers / Teacher Notes hidden until toggled on.
                    PdfLayer? answersLayer = null;
                    if (wantAnswersLayer && hasAnyAnswers)
                    {
                        stage = "create Answers OCG layer";
                        answersLayer = new PdfLayer("Answers", stampedPdf);
                        answersLayer.SetOn(true);
                    }

                    PdfLayer? teacherNotesLayer = null;
                    if (includeTeacherNotes && hasAnyNotes)
                    {
                        stage = "create Teacher Notes OCG layer";
                        teacherNotesLayer = new PdfLayer("Teacher Notes", stampedPdf);
                        teacherNotesLayer.SetOn(true);
                    }

                    int totalMerged = stampedPdf.GetNumberOfPages();
                    for (int i = 0; i < renderedPages.Count; i++)
                    {
                        int pageNum = pageStartNumbers[i];
                        if (pageNum < 1 || pageNum > totalMerged) continue;

                        var page = stampedPdf.GetPage(pageNum);
                        if (page == null) continue;

                        var data = renderedPages[i];

                        // Stamp Student Answers text layer (unflattened OCG)
                        if (data.AnswersOverlayBytes != null && answersLayer != null)
                        {
                            stage = $"stamp answers overlay page {pageNum}";
                            StampPdfOverlayOnLayer(stampedPdf, page, data.AnswersOverlayBytes, answersLayer);
                        }

                        // Draw Vector SVG answers onto the same Answers OCG layer
                        if (includeAnswers && data.Svgs.Count > 0)
                        {
                            stage = $"draw svgs page {pageNum}";
                            DrawSvgOverlaysOnPage(stampedPdf, page, data.Svgs, answersLayer);
                        }

                        // Stamp Teacher Notes text layer (unflattened OCG)
                        if (data.TeacherNotesOverlayBytes != null && teacherNotesLayer != null)
                        {
                            stage = $"stamp teacher notes overlay page {pageNum}";
                            StampPdfOverlayOnLayer(stampedPdf, page, data.TeacherNotesOverlayBytes, teacherNotesLayer);
                        }

                        // Add clickable in-page toggle buttons for the Answers layer
                        if (answersLayer != null && data.AnswerToggleButtons.Count > 0)
                        {
                            stage = $"add toggle buttons page {pageNum}";
                            AddOcgToggleAnnotationsToPage(page, data.AnswerToggleButtons, answersLayer);
                        }

                        // Add clickable website URI annotations
                        if (data.WebLinks.Count > 0)
                        {
                            stage = $"add web links page {pageNum}";
                            AddWebLinkAnnotationsToPage(page, data.WebLinks);
                        }

                        // Add internal page-jump annotations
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
                var topFrame = ex.StackTrace?
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault()?.Trim() ?? "";
                OnError?.Invoke(this, $"[{stage}] {ex.GetType().Name}: {ex.Message}\n{topFrame}");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                }
                catch { }
            }
        }

        private async Task<byte[]> ConvertHtmlToPdfBytesAsync(
            string html,
            PageSize pageSize,
            string tempDir,
            string? baseUri)
        {
            var fontProvider = await BuildFontProviderAsync(html, tempDir);
            var converterProperties = new ConverterProperties();
            converterProperties.SetFontProvider(fontProvider);
            converterProperties.SetCreateAcroForm(false);

            if (!string.IsNullOrWhiteSpace(baseUri))
            {
                converterProperties.SetBaseUri(baseUri);
            }

            using var ms = new MemoryStream();
            using (var writer = new PdfWriter(ms))
            using (var pdf = new PdfDocument(writer))
            {
                pdf.SetDefaultPageSize(pageSize);
                HtmlConverter.ConvertToPdf(html, pdf, converterProperties);
            }
            return ms.ToArray();
        }

        private static void StampPdfOverlayOnLayer(
            PdfDocument destPdf,
            PdfPage destPage,
            byte[] overlayPdfBytes,
            PdfLayer layer)
        {
            using var overlayMs = new MemoryStream(overlayPdfBytes);
            using var overlayReader = new PdfReader(overlayMs);
            using var overlayPdf = new PdfDocument(overlayReader);

            if (overlayPdf.GetNumberOfPages() == 0) return;

            var srcPage = overlayPdf.GetPage(1);
            var formXObj = srcPage.CopyAsFormXObject(destPdf);

            var resources = destPage.GetResources() ?? new PdfResources();
            var canvas = new PdfCanvas(destPage.NewContentStreamAfter(), resources, destPdf);
            canvas.BeginLayer(layer);
            canvas.AddXObjectAt(formXObj, 0, 0);
            canvas.EndLayer();
            canvas.Release();
        }

        private static void AddOcgToggleAnnotationsToPage(
            PdfPage page,
            List<ToggleButtonSpec> buttons,
            PdfLayer targetLayer)
        {
            var stateArray = new PdfArray();
            stateArray.Add(new PdfName("Toggle"));
            stateArray.Add(targetLayer.GetPdfObject());

            var actionDict = new PdfDictionary();
            actionDict.Put(PdfName.Type, PdfName.Action);
            actionDict.Put(PdfName.S, new PdfName("SetOCGState"));
            actionDict.Put(new PdfName("State"), stateArray);

            var toggleAction = new PdfAction(actionDict);

            foreach (var btn in buttons)
            {
                var rect = new Rectangle(btn.X, btn.Y, btn.Width, btn.Height);
                var annot = new PdfLinkAnnotation(rect);
                annot.SetAction(toggleAction);
                annot.SetHighlightMode(PdfAnnotation.HIGHLIGHT_INVERT);
                annot.SetBorder(new PdfArray(new float[] { 0, 0, 0 }));
                annot.SetContents("Toggle Answers");
                page.AddAnnotation(annot);
            }
        }

        private static bool HasClassInHtml(string html, string className)
        {
            return Regex.IsMatch(
                html,
                $@"\bclass\s*=\s*[""'][^""']*\b{Regex.Escape(className)}\b[^""']*[""']",
                RegexOptions.IgnoreCase);
        }

        private List<ToggleButtonSpec> ExtractAnswerToggleButtons(string html, float pageHeightPt, float pxToPt)
        {
            var buttons = new List<ToggleButtonSpec>();
            var matches = Regex.Matches(
                html,
                @"<img\b[^>]*\bclass=['""][^'""]*\bredbtn\b[^'""]*['""][^>]*>",
                RegexOptions.IgnoreCase);

            foreach (Match m in matches)
            {
                var tag = m.Value;
                float leftPx = 0f, topPx = 0f, widthPx = 28f, heightPx = 28f;

                var lMatch = Regex.Match(tag, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase);
                var tMatch = Regex.Match(tag, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase);
                if (!lMatch.Success || !tMatch.Success) continue;

                if (!TryParseFloat(lMatch.Groups[1].Value, out leftPx) ||
                    !TryParseFloat(tMatch.Groups[1].Value, out topPx))
                    continue;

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

        private async Task<List<ResourceLinkSpec>> ExtractResourceLinksAsync(
            string stepFilePath,
            string html,
            float pageHeightPt,
            float pxToPt)
        {
            var links = new List<ResourceLinkSpec>();
            var dir = Path.GetDirectoryName(stepFilePath) ?? "";
            var name = Path.GetFileNameWithoutExtension(stepFilePath);
            var dataXmlPath = Path.Combine(dir, name + "_data.xml");

            if (File.Exists(dataXmlPath))
            {
                try
                {
                    var raw = await File.ReadAllTextAsync(dataXmlPath);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var doc = new XmlDocument();
                        doc.LoadXml(raw);

                        if (doc.DocumentElement != null)
                        {
                            var items = doc.SelectNodes("//links/array/item") ?? doc.SelectNodes("//links//item");
                            if (items != null)
                            {
                                foreach (XmlNode item in items)
                                {
                                    var url = FirstNonEmpty(item,
                                        "teacherwebpath", "studentwebpath",
                                        "teacheriospath", "studentiospath",
                                        "teacherandroidpath", "studentandroidpath",
                                        "teacherpcpath", "studentpcpath",
                                        "teachermacpath", "studentmacpath",
                                        "path");

                                    if (string.IsNullOrWhiteSpace(url)) continue;

                                    url = NormalizeWebUrl(DecodeUrl(url));
                                    if (!IsOpenableWebUrl(url)) continue;

                                    var xStr = item.SelectSingleNode("x")?.InnerText ?? "";
                                    var yStr = item.SelectSingleNode("y")?.InnerText ?? "";
                                    if (!TryParseFloat(xStr, out float xPx) || !TryParseFloat(yStr, out float yPx))
                                        continue;

                                    var desc = DecodeUrl(item.SelectSingleNode("desc")?.InnerText ?? "");

                                    links.Add(new ResourceLinkSpec
                                    {
                                        Url = url,
                                        Description = desc,
                                        X = xPx * pxToPt,
                                        Y = pageHeightPt - ((yPx + 28f) * pxToPt),
                                        Width = 28f * pxToPt,
                                        Height = 28f * pxToPt
                                    });
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            var resBtnMatches = Regex.Matches(
                html,
                @"<img\b[^>]*\bclass=['""][^'""]*\bresbtn\b[^'""]*['""][^>]*>",
                RegexOptions.IgnoreCase);

            foreach (Match m in resBtnMatches)
            {
                var tag = m.Value;
                var urlMatch = Regex.Match(tag, @"\bdata-url=['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
                if (!urlMatch.Success) continue;

                var url = NormalizeWebUrl(System.Net.WebUtility.HtmlDecode(urlMatch.Groups[1].Value));
                if (!IsOpenableWebUrl(url)) continue;

                float leftPx = 0f, topPx = 0f;
                var lMatch = Regex.Match(tag, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase);
                var tMatch = Regex.Match(tag, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase);
                if (lMatch.Success) TryParseFloat(lMatch.Groups[1].Value, out leftPx);
                if (tMatch.Success) TryParseFloat(tMatch.Groups[1].Value, out topPx);

                var descMatch = Regex.Match(tag, @"\bdata-desc=['""]([^'""]*)['""]", RegexOptions.IgnoreCase);
                var desc = descMatch.Success ? System.Net.WebUtility.HtmlDecode(descMatch.Groups[1].Value) : "";

                links.Add(new ResourceLinkSpec
                {
                    Url = url,
                    Description = desc,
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
            var anchorMatches = Regex.Matches(
                html,
                @"<a\b[^>]*\bhref=['""]((?:https?://|www\.)[^'""]+)['""][^>]*style=['""]([^'""]*)['""][^>]*>",
                RegexOptions.IgnoreCase);

            foreach (Match m in anchorMatches)
            {
                var url = NormalizeWebUrl(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value));
                if (!IsOpenableWebUrl(url)) continue;

                var style = m.Groups[2].Value;
                float leftPx = 0f, topPx = 0f, wPx = 120f, hPx = 24f;

                if (Regex.Match(style, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } l)
                    TryParseFloat(l.Groups[1].Value, out leftPx);
                if (Regex.Match(style, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } t)
                    TryParseFloat(t.Groups[1].Value, out topPx);
                if (Regex.Match(style, @"\bwidth\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } w)
                    TryParseFloat(w.Groups[1].Value, out wPx);
                if (Regex.Match(style, @"\bheight\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } h)
                    TryParseFloat(h.Groups[1].Value, out hPx);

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
                var paneRegex = new Regex(
                    @"<splitpane\b(?<attrs>[^>]*)>(?<inner>[\s\S]*?)</splitpane>",
                    RegexOptions.IgnoreCase);

                foreach (Match m in paneRegex.Matches(html))
                {
                    string attrs = m.Groups["attrs"].Value;
                    string inner = m.Groups["inner"].Value;

                    var sectionMatch = Regex.Match(inner, @"BY_SplitPaneSection(?:Num)?[^>]*>([^<]+)<", RegexOptions.IgnoreCase);
                    var stepMatch = Regex.Match(inner, @"BY_SplitPane(?:Step|Page)(?:Num)?[^>]*>(\d+)<", RegexOptions.IgnoreCase);
                    if (!stepMatch.Success) continue;

                    if (!int.TryParse(stepMatch.Groups[1].Value.Trim(), out int stepNum)) continue;
                    string section = sectionMatch.Success ? sectionMatch.Groups[1].Value.Trim() : "";

                    int targetIdx = _bookService.FindPageIndex(section, stepNum);
                    if (targetIdx < 0) continue;

                    float leftPx = 0f, topPx = 0f, wPx = 32f, hPx = 32f;
                    var imgMatch = Regex.Match(inner, @"<img\b[^>]*style=['""]([^'""]*)['""]", RegexOptions.IgnoreCase);
                    string styleSource = imgMatch.Success ? imgMatch.Groups[1].Value : attrs;

                    if (Regex.Match(styleSource, @"\bleft\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } l)
                        TryParseFloat(l.Groups[1].Value, out leftPx);
                    if (Regex.Match(styleSource, @"\btop\s*:\s*(-?[\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } t)
                        TryParseFloat(t.Groups[1].Value, out topPx);
                    if (Regex.Match(styleSource, @"\bwidth\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } w)
                        TryParseFloat(w.Groups[1].Value, out wPx);
                    if (Regex.Match(styleSource, @"\bheight\s*:\s*([\d\.]+)px", RegexOptions.IgnoreCase) is { Success: true } h)
                        TryParseFloat(h.Groups[1].Value, out hPx);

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
                string key = $"{link.Url}|{rect.GetX():0.#}|{rect.GetY():0.#}|{rect.GetWidth():0.#}|{rect.GetHeight():0.#}";
                if (!seen.Add(key)) continue;

                var annot = new PdfLinkAnnotation(rect);
                annot.SetAction(PdfAction.CreateURI(link.Url));
                annot.SetHighlightMode(PdfAnnotation.HIGHLIGHT_INVERT);
                annot.SetBorder(new PdfArray(new float[] { 0, 0, 0 }));
                if (!string.IsNullOrWhiteSpace(link.Description))
                {
                    annot.SetContents(link.Description);
                }
                page.AddAnnotation(annot);
            }
        }

        private static void AddInternalJumpAnnotationsToPage(
            PdfDocument stampedPdf,
            PdfPage page,
            List<InternalJumpSpec> jumps,
            List<int> pageStartNumbers)
        {
            int totalMerged = stampedPdf.GetNumberOfPages();
            foreach (var jump in jumps)
            {
                if (jump.TargetPageIndex < 0 || jump.TargetPageIndex >= pageStartNumbers.Count) continue;
                int targetPdfPageNum = pageStartNumbers[jump.TargetPageIndex];
                if (targetPdfPageNum < 1 || targetPdfPageNum > totalMerged) continue;

                var targetPage = stampedPdf.GetPage(targetPdfPageNum);
                if (targetPage == null) continue;

                var rect = new Rectangle(jump.X, jump.Y, jump.Width, jump.Height);
                var annot = new PdfLinkAnnotation(rect);
                annot.SetAction(PdfAction.CreateGoTo(PdfExplicitDestination.CreateFit(targetPage)));
                annot.SetHighlightMode(PdfAnnotation.HIGHLIGHT_INVERT);
                annot.SetBorder(new PdfArray(new float[] { 0, 0, 0 }));
                if (!string.IsNullOrWhiteSpace(jump.Description))
                {
                    annot.SetContents(jump.Description);
                }
                page.AddAnnotation(annot);
            }
        }

        private static void AddBookmarks(
            PdfDocument stampedPdf,
            List<RenderedPageData> renderedPages,
            List<int> pageStartNumbers)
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
            if (trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                return "https://" + trimmed;
            return trimmed;
        }

        private static bool IsOpenableWebUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static string DecodeUrl(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            try
            {
                var s = Regex.Replace(raw, @"%u([0-9A-Fa-f]{4})",
                    m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
                return Uri.UnescapeDataString(Uri.UnescapeDataString(s)).Trim();
            }
            catch
            {
                return raw.Trim();
            }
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
            float widthPx = 1024f;
            float heightPx = 1344f;

            var rezTagMatch = Regex.Match(html, @"<[^>]*\bid\s*=\s*[""']rez[""'][^>]*>", RegexOptions.IgnoreCase);
            if (rezTagMatch.Success)
            {
                string rezTag = rezTagMatch.Value;
                var wMatch = Regex.Match(rezTag, @"\bwidth\s*:\s*([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
                var hMatch = Regex.Match(rezTag, @"\bheight\s*:\s*([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);

                if (wMatch.Success && TryParseFloat(wMatch.Groups[1].Value, out float w) && w > 0)
                    widthPx = w;
                if (hMatch.Success && TryParseFloat(hMatch.Groups[1].Value, out float h) && h > 0)
                    heightPx = h;
            }

            return (widthPx, heightPx);
        }

        private static string SanitizeUris(string html)
        {
            html = Regex.Replace(
                html,
                @"\bsrc\s*=\s*([""'])\s*\1",
                @"src=""about:blank""",
                RegexOptions.IgnoreCase);

            html = Regex.Replace(
                html,
                @"url\(\s*([""']?)\s*\1\s*\)",
                "none",
                RegexOptions.IgnoreCase);

            return html;
        }

        private class SvgOverlay
        {
            public string PathD { get; set; } = "";
            public float X { get; set; }
            public float Y { get; set; }
            public float W { get; set; }
            public float H { get; set; }
            public float ScaleX { get; set; } = 1.0f;
            public float ScaleY { get; set; } = 1.0f;
        }

        private class AnswerPositions
        {
            public List<SvgOverlay> Svgs { get; } = new();
        }

        private AnswerPositions ExtractAnswerPositions(string html, float pageHeight, float pxToPt)
        {
            var result = new AnswerPositions();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            var svgRegex = new Regex(
                @"<svg\b(?<tag>[^>]*\bclass=[""'][^""']*\btbred\b[^""']*[""'][^>]*)>(?<content>[\s\S]*?)</svg>",
                RegexOptions.IgnoreCase);

            foreach (Match sm in svgRegex.Matches(html))
            {
                string tag = sm.Groups["tag"].Value;
                string content = sm.Groups["content"].Value;

                float leftPx = 0f, topPx = 0f, widthPx = 82f, heightPx = 32f;

                var leftMatch = Regex.Match(tag, @"(?:^|[;""'\s])left\s*:\s*(-?[\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
                var topMatch = Regex.Match(tag, @"(?:^|[;""'\s])top\s*:\s*(-?[\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
                var widthMatch = Regex.Match(tag, @"\bwidth\s*(?:=|:)\s*[""']?([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
                var heightMatch = Regex.Match(tag, @"\bheight\s*(?:=|:)\s*[""']?([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);

                if (leftMatch.Success && TryParseFloat(leftMatch.Groups[1].Value, out float parsedLeft)) leftPx = parsedLeft;
                if (topMatch.Success && TryParseFloat(topMatch.Groups[1].Value, out float parsedTop)) topPx = parsedTop;
                if (widthMatch.Success && TryParseFloat(widthMatch.Groups[1].Value, out float parsedWidth) && parsedWidth > 0) widthPx = parsedWidth;
                if (heightMatch.Success && TryParseFloat(heightMatch.Groups[1].Value, out float parsedHeight) && parsedHeight > 0) heightPx = parsedHeight;

                var translateMatch = Regex.Match(tag, @"transform\s*:\s*translate\(\s*(-?[\d\.]+)(?:px)?(?:\s*,\s*(-?[\d\.]+)(?:px)?)?\s*\)", RegexOptions.IgnoreCase);
                if (translateMatch.Success)
                {
                    if (TryParseFloat(translateMatch.Groups[1].Value, out float tx)) leftPx += tx;
                    if (translateMatch.Groups[2].Success && TryParseFloat(translateMatch.Groups[2].Value, out float ty)) topPx += ty;
                }

                float x = leftPx * pxToPt;
                float y = pageHeight - ((topPx + heightPx) * pxToPt);
                float w = widthPx * pxToPt;
                float h = heightPx * pxToPt;

                float vbWidth = widthPx;
                float vbHeight = heightPx;

                var viewBoxMatch = Regex.Match(tag, @"\bviewBox=[""']\s*(-?[\d\.]+)[,\s]+(-?[\d\.]+)[,\s]+([\d\.]+)[,\s]+([\d\.]+)\s*[""']", RegexOptions.IgnoreCase);
                if (viewBoxMatch.Success &&
                    TryParseFloat(viewBoxMatch.Groups[3].Value, out float parsedVbW) && parsedVbW > 0 &&
                    TryParseFloat(viewBoxMatch.Groups[4].Value, out float parsedVbH) && parsedVbH > 0)
                {
                    vbWidth = parsedVbW;
                    vbHeight = parsedVbH;
                }

                float scaleX = w / vbWidth;
                float scaleY = h / vbHeight;

                foreach (var d in ExtractAllShapePaths(content))
                {
                    string key = $"{leftPx:0.##}|{topPx:0.##}|{widthPx:0.##}|{heightPx:0.##}|{d}";
                    if (!seen.Add(key)) continue;

                    result.Svgs.Add(new SvgOverlay
                    {
                        PathD = d,
                        X = x,
                        Y = y,
                        W = w,
                        H = h,
                        ScaleX = scaleX,
                        ScaleY = scaleY
                    });
                }
            }

            return result;
        }

        private static IEnumerable<string> ExtractAllShapePaths(string svgContent)
        {
            foreach (Match m in Regex.Matches(svgContent, @"<path\b[^>]*\bd=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
                yield return m.Groups[1].Value;

            foreach (Match m in Regex.Matches(svgContent, @"<line\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var attrs = m.Groups[1].Value;
                if (TryGetAttr(attrs, "x1", out float x1) && TryGetAttr(attrs, "y1", out float y1) &&
                    TryGetAttr(attrs, "x2", out float x2) && TryGetAttr(attrs, "y2", out float y2))
                {
                    yield return $"M {F(x1)} {F(y1)} L {F(x2)} {F(y2)}";
                }
            }

            foreach (Match m in Regex.Matches(svgContent, @"<circle\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var attrs = m.Groups[1].Value;
                TryGetAttr(attrs, "cx", out float cx);
                TryGetAttr(attrs, "cy", out float cy);
                if (TryGetAttr(attrs, "r", out float r) && r > 0)
                    yield return EllipseToPath(cx, cy, r, r);
            }

            foreach (Match m in Regex.Matches(svgContent, @"<ellipse\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var attrs = m.Groups[1].Value;
                TryGetAttr(attrs, "cx", out float cx);
                TryGetAttr(attrs, "cy", out float cy);
                if (TryGetAttr(attrs, "rx", out float rx) && TryGetAttr(attrs, "ry", out float ry) && rx > 0 && ry > 0)
                    yield return EllipseToPath(cx, cy, rx, ry);
            }

            foreach (Match m in Regex.Matches(svgContent, @"<rect\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var attrs = m.Groups[1].Value;
                TryGetAttr(attrs, "x", out float rx);
                TryGetAttr(attrs, "y", out float ry);
                if (TryGetAttr(attrs, "width", out float rw) && TryGetAttr(attrs, "height", out float rh))
                    yield return $"M {F(rx)} {F(ry)} L {F(rx + rw)} {F(ry)} L {F(rx + rw)} {F(ry + rh)} L {F(rx)} {F(ry + rh)} Z";
            }

            foreach (Match m in Regex.Matches(svgContent, @"<(polygon|polyline)\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                bool closed = m.Groups[1].Value.Equals("polygon", StringComparison.OrdinalIgnoreCase);
                var ptsMatch = Regex.Match(m.Groups[2].Value, @"\bpoints=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (!ptsMatch.Success) continue;

                var nums = Regex.Matches(ptsMatch.Groups[1].Value, @"-?\d*\.?\d+");
                if (nums.Count < 4) continue;

                var sb = new StringBuilder();
                for (int i = 0; i + 1 < nums.Count; i += 2)
                {
                    sb.Append(i == 0 ? "M " : "L ");
                    sb.Append(nums[i].Value).Append(' ').Append(nums[i + 1].Value).Append(' ');
                }
                if (closed) sb.Append('Z');
                yield return sb.ToString();
            }
        }

        private static string EllipseToPath(float cx, float cy, float rx, float ry)
        {
            const float k = 0.55228475f;
            float ox = rx * k, oy = ry * k;
            return $"M {F(cx - rx)} {F(cy)} " +
                   $"C {F(cx - rx)} {F(cy - oy)}, {F(cx - ox)} {F(cy - ry)}, {F(cx)} {F(cy - ry)} " +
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

        private void DrawSvgOverlaysOnPage(PdfDocument pdf, PdfPage pdfPage, List<SvgOverlay> svgs, PdfLayer? layer)
        {
            if (svgs.Count == 0) return;
            var bookRed = new DeviceRgb(228, 4, 119);
            var resources = pdfPage.GetResources() ?? new PdfResources();

            var canvas = new PdfCanvas(pdfPage.NewContentStreamAfter(), resources, pdf);
            if (layer != null)
            {
                canvas.BeginLayer(layer);
            }

            canvas.SetStrokeColor(bookRed);
            canvas.SetLineWidth(1.0f);

            foreach (var shape in svgs)
            {
                DrawSvgPath(canvas, shape);
                canvas.Stroke();
            }

            if (layer != null)
            {
                canvas.EndLayer();
            }

            canvas.Release();
        }

        private void DrawSvgPath(PdfCanvas canvas, SvgOverlay shape)
        {
            try
            {
                var matches = Regex.Matches(shape.PathD, @"([a-zA-Z])|([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)");
                float currentX = 0f, currentY = 0f;
                float startX = 0f, startY = 0f;
                float? lastCubicCtrlX = null, lastCubicCtrlY = null;
                float? lastQuadCtrlX = null, lastQuadCtrlY = null;
                bool startNewSubpath = true;

                float ToPdfX(float svgX) => shape.X + svgX * shape.ScaleX;
                float ToPdfY(float svgY) => shape.Y + shape.H - (svgY * shape.ScaleY);

                int i = 0;
                char currentCmd = '\0';

                while (i < matches.Count)
                {
                    string token = matches[i].Value;
                    if (token.Length == 1 && char.IsLetter(token[0]))
                    {
                        currentCmd = token[0];
                        i++;
                        if (char.ToUpperInvariant(currentCmd) == 'Z')
                        {
                            canvas.ClosePath();
                            currentX = startX;
                            currentY = startY;
                            startNewSubpath = true;
                            lastCubicCtrlX = lastCubicCtrlY = lastQuadCtrlX = lastQuadCtrlY = null;
                            currentCmd = '\0';
                        }
                        continue;
                    }

                    if (currentCmd == '\0')
                    {
                        i++;
                        continue;
                    }

                    bool isRel = char.IsLower(currentCmd);
                    char upper = char.ToUpperInvariant(currentCmd);

                    if (upper == 'H')
                    {
                        if (!TryParseFloat(matches[i++].Value, out float x)) break;
                        currentX = isRel ? currentX + x : x;
                        canvas.LineTo(ToPdfX(currentX), ToPdfY(currentY));
                        lastCubicCtrlX = lastCubicCtrlY = lastQuadCtrlX = lastQuadCtrlY = null;
                    }
                    else if (upper == 'V')
                    {
                        if (!TryParseFloat(matches[i++].Value, out float y)) break;
                        currentY = isRel ? currentY + y : y;
                        canvas.LineTo(ToPdfX(currentX), ToPdfY(currentY));
                        lastCubicCtrlX = lastCubicCtrlY = lastQuadCtrlX = lastQuadCtrlY = null;
                    }
                    else if (upper == 'M' || upper == 'L' || upper == 'T')
                    {
                        if (i + 1 >= matches.Count ||
                            !TryParseFloat(matches[i++].Value, out float p1) ||
                            !TryParseFloat(matches[i++].Value, out float p2)) break;

                        float nx = isRel ? currentX + p1 : p1;
                        float ny = isRel ? currentY + p2 : p2;

                        if (upper == 'M')
                        {
                            if (startNewSubpath) { startX = nx; startY = ny; startNewSubpath = false; }
                            canvas.MoveTo(ToPdfX(nx), ToPdfY(ny));
                            currentX = nx;
                            currentY = ny;
                            currentCmd = isRel ? 'l' : 'L';
                            lastCubicCtrlX = lastCubicCtrlY = lastQuadCtrlX = lastQuadCtrlY = null;
                        }
                        else if (upper == 'L')
                        {
                            canvas.LineTo(ToPdfX(nx), ToPdfY(ny));
                            currentX = nx;
                            currentY = ny;
                            lastCubicCtrlX = lastCubicCtrlY = lastQuadCtrlX = lastQuadCtrlY = null;
                        }
                        else
                        {
                            float cx = lastQuadCtrlX.HasValue ? 2 * currentX - lastQuadCtrlX.Value : currentX;
                            float cy = lastQuadCtrlY.HasValue ? 2 * currentY - lastQuadCtrlY.Value : currentY;
                            float q1x = currentX + 2f / 3f * (cx - currentX);
                            float q1y = currentY + 2f / 3f * (cy - currentY);
                            float q2x = nx + 2f / 3f * (cx - nx);
                            float q2y = ny + 2f / 3f * (cy - ny);
                            canvas.CurveTo(ToPdfX(q1x), ToPdfY(q1y), ToPdfX(q2x), ToPdfY(q2y), ToPdfX(nx), ToPdfY(ny));
                            lastQuadCtrlX = cx;
                            lastQuadCtrlY = cy;
                            currentX = nx;
                            currentY = ny;
                        }
                    }
                    else if (upper == 'S' || upper == 'Q')
                    {
                        if (i + 3 >= matches.Count ||
                            !TryParseFloat(matches[i++].Value, out float p1) ||
                            !TryParseFloat(matches[i++].Value, out float p2) ||
                            !TryParseFloat(matches[i++].Value, out float p3) ||
                            !TryParseFloat(matches[i++].Value, out float p4)) break;

                        float ex = isRel ? currentX + p3 : p3;
                        float ey = isRel ? currentY + p4 : p4;

                        if (upper == 'S')
                        {
                            float x1 = lastCubicCtrlX.HasValue ? 2 * currentX - lastCubicCtrlX.Value : currentX;
                            float y1 = lastCubicCtrlY.HasValue ? 2 * currentY - lastCubicCtrlY.Value : currentY;
                            float x2 = isRel ? currentX + p1 : p1;
                            float y2 = isRel ? currentY + p2 : p2;
                            canvas.CurveTo(ToPdfX(x1), ToPdfY(y1), ToPdfX(x2), ToPdfY(y2), ToPdfX(ex), ToPdfY(ey));
                            lastCubicCtrlX = x2;
                            lastCubicCtrlY = y2;
                            currentX = ex;
                            currentY = ey;
                        }
                        else
                        {
                            float cx = isRel ? currentX + p1 : p1;
                            float cy = isRel ? currentY + p2 : p2;
                            float q1x = currentX + 2f / 3f * (cx - currentX);
                            float q1y = currentY + 2f / 3f * (cy - currentY);
                            float q2x = ex + 2f / 3f * (cx - ex);
                            float q2y = ey + 2f / 3f * (cy - ey);
                            canvas.CurveTo(ToPdfX(q1x), ToPdfY(q1y), ToPdfX(q2x), ToPdfY(q2y), ToPdfX(ex), ToPdfY(ey));
                            lastQuadCtrlX = cx;
                            lastQuadCtrlY = cy;
                            currentX = ex;
                            currentY = ey;
                        }
                    }
                    else if (upper == 'C')
                    {
                        if (i + 5 >= matches.Count ||
                            !TryParseFloat(matches[i++].Value, out float p1) ||
                            !TryParseFloat(matches[i++].Value, out float p2) ||
                            !TryParseFloat(matches[i++].Value, out float p3) ||
                            !TryParseFloat(matches[i++].Value, out float p4) ||
                            !TryParseFloat(matches[i++].Value, out float p5) ||
                            !TryParseFloat(matches[i++].Value, out float p6)) break;

                        float x1 = isRel ? currentX + p1 : p1;
                        float y1 = isRel ? currentY + p2 : p2;
                        float x2 = isRel ? currentX + p3 : p3;
                        float y2 = isRel ? currentY + p4 : p4;
                        float x3 = isRel ? currentX + p5 : p5;
                        float y3 = isRel ? currentY + p6 : p6;

                        canvas.CurveTo(ToPdfX(x1), ToPdfY(y1), ToPdfX(x2), ToPdfY(y2), ToPdfX(x3), ToPdfY(y3));
                        lastCubicCtrlX = x2;
                        lastCubicCtrlY = y2;
                        currentX = x3;
                        currentY = y3;
                    }
                    else if (upper == 'A')
                    {
                        if (i + 6 >= matches.Count ||
                            !TryParseFloat(matches[i++].Value, out float rx) ||
                            !TryParseFloat(matches[i++].Value, out float ry) ||
                            !TryParseFloat(matches[i++].Value, out float xRotDeg) ||
                            !TryParseFloat(matches[i++].Value, out float largeArcFlag) ||
                            !TryParseFloat(matches[i++].Value, out float sweepFlag) ||
                            !TryParseFloat(matches[i++].Value, out float x) ||
                            !TryParseFloat(matches[i++].Value, out float y)) break;

                        float ex = isRel ? currentX + x : x;
                        float ey = isRel ? currentY + y : y;

                        foreach (var (c1x, c1y, c2x, c2y, px, py) in ArcToCubics(
                            currentX, currentY, rx, ry, xRotDeg, largeArcFlag != 0f, sweepFlag != 0f, ex, ey))
                        {
                            canvas.CurveTo(ToPdfX(c1x), ToPdfY(c1y), ToPdfX(c2x), ToPdfY(c2y), ToPdfX(px), ToPdfY(py));
                        }

                        currentX = ex;
                        currentY = ey;
                        lastCubicCtrlX = lastCubicCtrlY = lastQuadCtrlX = lastQuadCtrlY = null;
                    }
                    else
                    {
                        i++;
                    }
                }
            }
            catch { }
        }

        private static IEnumerable<(float c1x, float c1y, float c2x, float c2y, float x, float y)> ArcToCubics(
            float x1, float y1, float rx, float ry, float phiDeg, bool largeArc, bool sweep, float x2, float y2)
        {
            if (Math.Abs(x1 - x2) < 1e-5f && Math.Abs(y1 - y2) < 1e-5f) yield break;
            rx = Math.Abs(rx);
            ry = Math.Abs(ry);
            if (rx < 1e-5f || ry < 1e-5f)
            {
                yield return (x1, y1, x2, y2, x2, y2);
                yield break;
            }

            double phi = phiDeg * Math.PI / 180.0;
            double cosPhi = Math.Cos(phi), sinPhi = Math.Sin(phi);

            double dx2 = (x1 - x2) / 2.0, dy2 = (y1 - y2) / 2.0;
            double x1p = cosPhi * dx2 + sinPhi * dy2;
            double y1p = -sinPhi * dx2 + cosPhi * dy2;

            double rxSq = rx * rx, rySq = ry * ry;
            double x1pSq = x1p * x1p, y1pSq = y1p * y1p;
            double lambda = x1pSq / rxSq + y1pSq / rySq;
            if (lambda > 1.0)
            {
                double s = Math.Sqrt(lambda);
                rx *= (float)s;
                ry *= (float)s;
                rxSq = rx * rx;
                rySq = ry * ry;
            }

            double num = Math.Max(0.0, rxSq * rySq - rxSq * y1pSq - rySq * x1pSq);
            double den = rxSq * y1pSq + rySq * x1pSq;
            double factor = Math.Sqrt(num / den) * (largeArc == sweep ? -1.0 : 1.0);

            double cxp = factor * (rx * y1p / ry);
            double cyp = factor * (-ry * x1p / rx);

            double cx = cosPhi * cxp - sinPhi * cyp + (x1 + x2) / 2.0;
            double cy = sinPhi * cxp + cosPhi * cyp + (y1 + y2) / 2.0;

            static double Angle(double ux, double uy, double vx, double vy)
            {
                double dot = ux * vx + uy * vy;
                double len = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
                double cos = Math.Clamp(dot / Math.Max(len, 1e-9), -1.0, 1.0);
                double ang = Math.Acos(cos);
                return (ux * vy - uy * vx < 0) ? -ang : ang;
            }

            double ux = (x1p - cxp) / rx, uy = (y1p - cyp) / ry;
            double vx = (-x1p - cxp) / rx, vy = (-y1p - cyp) / ry;

            double theta1 = Angle(1.0, 0.0, ux, uy);
            double deltaTheta = Angle(ux, uy, vx, vy);

            if (!sweep && deltaTheta > 0) deltaTheta -= 2.0 * Math.PI;
            if (sweep && deltaTheta < 0) deltaTheta += 2.0 * Math.PI;

            int segments = Math.Max(1, (int)Math.Ceiling(Math.Abs(deltaTheta) / (Math.PI / 2.0)));
            double step = deltaTheta / segments;

            double curAngle = theta1;
            for (int s = 0; s < segments; s++)
            {
                double nextAngle = curAngle + step;
                double alpha = 4.0 / 3.0 * Math.Tan((nextAngle - curAngle) / 4.0);

                double sin1 = Math.Sin(curAngle), cos1 = Math.Cos(curAngle);
                double sin2 = Math.Sin(nextAngle), cos2 = Math.Cos(nextAngle);

                double p1x = cos1 - alpha * sin1;
                double p1y = sin1 + alpha * cos1;
                double p2x = cos2 + alpha * sin2;
                double p2y = sin2 - alpha * cos2;

                double MapX(double ex, double ey) => cx + cosPhi * rx * ex - sinPhi * ry * ey;
                double MapY(double ex, double ey) => cy + sinPhi * rx * ex + cosPhi * ry * ey;

                yield return (
                    (float)MapX(p1x, p1y),
                    (float)MapY(p1x, p1y),
                    (float)MapX(p2x, p2y),
                    (float)MapY(p2x, p2y),
                    (float)MapX(cos2, sin2),
                    (float)MapY(cos2, sin2)
                );

                curAngle = nextAngle;
            }
        }

        private bool TryParseFloat(string s, out float result)
        {
            return float.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out result);
        }

        private async Task<FontProvider> BuildFontProviderAsync(string html, string tempDir)
        {
            var provider = new DefaultFontProvider(false, false, false);
            bool anyRegistered = false;

            if (_extractedFontPath != null && File.Exists(_extractedFontPath))
            {
                try
                {
                    provider.AddFont(_extractedFontPath);
                    return provider;
                }
                catch { }
            }

            foreach (Match fontFace in Regex.Matches(html, @"@font-face\s*\{[^}]*\}", RegexOptions.IgnoreCase))
            {
                var base64Match = Regex.Match(fontFace.Value, @"base64,([^""']+)\)", RegexOptions.IgnoreCase);
                if (!base64Match.Success) continue;

                try
                {
                    var fontBytes = Convert.FromBase64String(base64Match.Groups[1].Value);

                    if (_extractedFontPath == null || !File.Exists(_extractedFontPath))
                    {
                        _extractedFontPath = Path.Combine(tempDir, "book_font.ttf");
                        await File.WriteAllBytesAsync(_extractedFontPath, fontBytes);
                    }

                    provider.AddFont(_extractedFontPath);
                    anyRegistered = true;
                }
                catch { }

                if (anyRegistered) break;
            }

            if (!anyRegistered)
            {
                provider = new DefaultFontProvider(true, true, true);
            }

            return provider;
        }

        private static string InjectBasePdfCss(
            string html,
            float widthPx,
            float heightPx,
            float pxToPt,
            bool keepRedButtons)
        {
            string widthPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string heightPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

            string buttonHideSelector = keepRedButtons
                ? ".hideBtn, img.hideBtn, img.hsgbtn, img.has2btn"
                : ".hideBtn, img.hideBtn, img.redbtn, img.hsgbtn, img.has2btn";

            var css = $@"
<style>
    @page {{ size: {widthPt}pt {heightPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {widthPt}pt !important; height: {heightPt}pt !important; overflow: visible !important; background: #fff !important; }}
    .page-container {{ position: relative !important; width: {widthPt}pt !important; height: {heightPt}pt !important; transform: scale(1) !important; transform-origin: top left !important; margin: 0 !important; }}
    img {{ max-width: 100% !important; height: auto !important; }}

    /* Base pass: hide answers, teacher notes, SVGs, and non-interactive buttons so they are NOT flattened */
    {buttonHideSelector}, svg.tbred, div.tbred, div.tbnote, pane.redAnswer {{ display: none !important; visibility: hidden !important; }}
</style>";

            if (html.Contains("<head>", StringComparison.OrdinalIgnoreCase))
                return Regex.Replace(html, "<head>", "<head>" + css, RegexOptions.IgnoreCase);
            return css + html;
        }

        private static string InjectOverlayPdfCss(
            string html,
            float widthPx,
            float heightPx,
            float pxToPt,
            string targetClass)
        {
            string widthPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string heightPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

            var css = $@"
<style>
    @page {{ size: {widthPt}pt {heightPt}pt; margin: 0 !important; }}
    html, body, #rez, .page-container {{
        margin: 0 !important;
        padding: 0 !important;
        width: {widthPt}pt !important;
        height: {heightPt}pt !important;
        overflow: visible !important;
        background: transparent !important;
        background-color: transparent !important;
        background-image: none !important;
    }}
    .page-container {{ position: relative !important; transform: scale(1) !important; transform-origin: top left !important; }}

    /* Hide all base content while preserving exact layout coordinates */
    body * {{ visibility: hidden !important; background-image: none !important; }}

    /* Hide SVGs (drawn as vectors directly on the OCG layer) and non-target overlays */
    svg.tbred, .hideBtn, img.hideBtn, img.redbtn, img.hsgbtn, img.has2btn {{ display: none !important; visibility: hidden !important; }}

    /* Expose only the target layer class */
    pane.redAnswer {{ display: block !important; }}
    div.{targetClass} {{ display: block !important; visibility: visible !important; color: #E40477 !important; }}
    div.{targetClass} * {{ visibility: visible !important; color: #E40477 !important; }}
</style>";

            if (html.Contains("<head>", StringComparison.OrdinalIgnoreCase))
                return Regex.Replace(html, "<head>", "<head>" + css, RegexOptions.IgnoreCase);
            return css + html;
        }

        private async Task<string> ExtractBase64ImagesAsync(string html, string tempDir, int pageIndex)
        {
            var matches = Regex.Matches(html,
                @"src=""(data:image/([^;]+);base64,([^""]+))""",
                RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                var dataUri = match.Groups[1].Value;
                var ext = match.Groups[2].Value;
                var base64 = match.Groups[3].Value;

                var fileName = $"img_{pageIndex}_{Guid.NewGuid():N}.{ext}";
                var filePath = Path.Combine(tempDir, fileName);

                try
                {
                    await File.WriteAllBytesAsync(filePath, Convert.FromBase64String(base64));
                    var fileUri = new Uri(filePath).AbsoluteUri;
                    html = html.Replace(dataUri, fileUri);
                }
                catch { }
            }
            return html;
        }
    }
}
