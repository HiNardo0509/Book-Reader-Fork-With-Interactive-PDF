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
using iText.Svg.Converter;
using iText.Svg.Processors.Impl;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;

using Color = iText.Kernel.Colors.Color;
using Path = System.IO.Path;
using Rectangle = iText.Kernel.Geom.Rectangle;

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

        private sealed class InteractiveGroupSpec
        {
            public string Id { get; set; } = "";
            public string OriginalImgTag { get; set; } = "";
            public string? IconFilePath { get; set; }
            public bool IconIsSvg { get; set; }
            public bool StampSvgOnCanvas { get; set; }
            public float LeftPx { get; set; }
            public float TopPx { get; set; }
            public float WidthPx { get; set; } = 28f;
            public float HeightPx { get; set; } = 28f;
            public bool IsTeacherNotes { get; set; }
            public HashSet<string> TargetLinkNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class RenderedGroupOverlay
        {
            public InteractiveGroupSpec Group { get; set; } = new();
            public byte[]? OverlayPdfBytes { get; set; }
            public List<Rectangle> HtmlCropRects { get; set; } = new();
            public List<SvgOverlay> Svgs { get; set; } = new();
        }

        private sealed class SvgOverlay
        {
            public string RawSvgMarkup { get; set; } = "";
            public List<string> PathDs { get; set; } = new();
            public float X { get; set; }
            public float Y { get; set; }
            public float W { get; set; }
            public float H { get; set; }
            public float ViewBoxX { get; set; }
            public float ViewBoxY { get; set; }
            public float ScaleX { get; set; } = 1.0f;
            public float ScaleY { get; set; } = 1.0f;
            public float StrokeWidth { get; set; } = 1.2f;
            public DeviceRgb StrokeColor { get; set; } = new DeviceRgb(207, 0, 92);
        }

        private sealed class RenderedPageData
        {
            public byte[] BasePdfBytes { get; set; } = Array.Empty<byte>();
            public List<RenderedGroupOverlay> GroupOverlays { get; set; } = new();
            public byte[]? FallbackAnswersOverlayBytes { get; set; }
            public List<Rectangle> FallbackAnswerCropRects { get; set; } = new();
            public byte[]? FallbackTeacherNotesOverlayBytes { get; set; }
            public List<Rectangle> FallbackNoteCropRects { get; set; } = new();
            public string FilePath { get; set; } = "";
            public List<SvgOverlay> FallbackAnswerSvgs { get; set; } = new();
            public List<SvgOverlay> FallbackNoteSvgs { get; set; } = new();
            public List<ResourceLinkSpec> WebLinks { get; set; } = new();
            public List<InternalJumpSpec> InternalJumps { get; set; } = new();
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

                const float pxToPt = 0.75f; // 96 CSS px -> 72 PDF pt (exact 1:1)
                var renderedPages = new List<RenderedPageData>(totalPages);
                var svgConvertibilityCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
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
                    var pageDir = Path.GetDirectoryName(filePath);

                    stage = $"page {i + 1}: prepare assets";
                    string sharedHtml = await ExtractDataUriImagesAsync(rawHtml, tempDir, i);
                    sharedHtml = SanitizeUris(sharedHtml);
                    sharedHtml = ResolveButtonIconSources(sharedHtml, pageDir);

                    stage = $"page {i + 1}: extract interactivity";
                    var resourceLinks = await ExtractResourceLinksAsync(filePath, sharedHtml, pageSize.GetHeight(), pxToPt);
                    var htmlWebLinks = ExtractHtmlWebLinks(sharedHtml, pageSize.GetHeight(), pxToPt);
                    var allWebLinks = resourceLinks.Concat(htmlWebLinks).ToList();
                    var internalJumps = ExtractInternalSplitPaneJumps(sharedHtml, pageSize.GetHeight(), pxToPt);

                    var interactiveGroups = ParseInteractiveGroups(sharedHtml, wantAnswers, includeTeacherNotes, pageDir);

                    string? baseUri = null;
                    if (!string.IsNullOrWhiteSpace(pageDir) && Directory.Exists(pageDir))
                    {
                        var normalizedDir = pageDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                            + Path.DirectorySeparatorChar;
                        baseUri = new Uri(normalizedDir).AbsoluteUri;
                    }

                    // Pass B first: per-button 1:1 overlays + tight bounding boxes, and verify built-in SVG icons
                    var groupOverlays = new List<RenderedGroupOverlay>();
                    foreach (var grp in interactiveGroups)
                    {
                        stage = $"page {i + 1}: html2pdf group {grp.Id}";
                        var (groupHtml, htmlCropRects, groupSvgs) = BuildGroupOverlayContent(
                            sharedHtml, grp, htmlWidthPx, htmlHeightPx, pageSize.GetWidth(), pageSize.GetHeight(), pxToPt);

                        if (string.IsNullOrEmpty(groupHtml) && groupSvgs.Count == 0)
                            continue;

                        byte[]? groupBytes = null;
                        if (!string.IsNullOrEmpty(groupHtml))
                            groupBytes = await ConvertHtmlToPdfBytesAsync(groupHtml, pageSize, tempDir, baseUri, pageDir);

                        if (grp.IconIsSvg && !string.IsNullOrEmpty(grp.IconFilePath))
                            grp.StampSvgOnCanvas = CanConvertSvgFile(grp.IconFilePath, svgConvertibilityCache);

                        groupOverlays.Add(new RenderedGroupOverlay
                        {
                            Group = grp,
                            OverlayPdfBytes = groupBytes,
                            HtmlCropRects = htmlCropRects,
                            Svgs = groupSvgs
                        });
                    }

                    // Pass A: Clean 1:1 base page (only hides SVG icons guaranteed to stamp directly onto the page canvas)
                    stage = $"page {i + 1}: html2pdf base";
                    string baseHtml = BuildBasePageHtml(
                        sharedHtml, interactiveGroups, wantAnswers, includeTeacherNotes, htmlWidthPx, htmlHeightPx, pxToPt);
                    byte[] baseBytes = await ConvertHtmlToPdfBytesAsync(baseHtml, pageSize, tempDir, baseUri, pageDir);

                    // Pass C: Fallback page-wide overlays ONLY if a page has unbound answers/notes with zero native trigger icons
                    byte[]? fallbackAnswersBytes = null;
                    var fallbackAnswerCropRects = new List<Rectangle>();
                    byte[]? fallbackNotesBytes = null;
                    var fallbackNoteCropRects = new List<Rectangle>();
                    var fallbackAnswerSvgs = new List<SvgOverlay>();
                    var fallbackNoteSvgs = new List<SvgOverlay>();

                    bool hasAnswerGroups = groupOverlays.Any(g => !g.Group.IsTeacherNotes);
                    bool hasNoteGroups = groupOverlays.Any(g => g.Group.IsTeacherNotes);

                    if (wantAnswers && !hasAnswerGroups && (HasClassInHtml(sharedHtml, "tbred") || HasClassInHtml(sharedHtml, "redAnswer")))
                    {
                        stage = $"page {i + 1}: html2pdf fallback answers overlay";
                        fallbackAnswerSvgs = ExtractSvgOverlaysFromHtml(sharedHtml, "tbred", pageSize.GetHeight(), pxToPt, new DeviceRgb(207, 0, 92));
                        fallbackAnswerCropRects = ExtractFallbackHtmlCropRects(sharedHtml, isNotes: false, htmlWidthPx, htmlHeightPx, pageSize.GetWidth(), pageSize.GetHeight(), pxToPt);
                        string ansHtml = InjectFallbackOverlayPdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt, isNotes: false);
                        fallbackAnswersBytes = await ConvertHtmlToPdfBytesAsync(ansHtml, pageSize, tempDir, baseUri, pageDir);
                    }

                    if (includeTeacherNotes && !hasNoteGroups && HasClassInHtml(sharedHtml, "tbnote"))
                    {
                        stage = $"page {i + 1}: html2pdf fallback notes overlay";
                        fallbackNoteSvgs = ExtractSvgOverlaysFromHtml(sharedHtml, "tbnote", pageSize.GetHeight(), pxToPt, new DeviceRgb(41, 103, 179));
                        fallbackNoteCropRects = ExtractFallbackHtmlCropRects(sharedHtml, isNotes: true, htmlWidthPx, htmlHeightPx, pageSize.GetWidth(), pageSize.GetHeight(), pxToPt);
                        string notesHtml = InjectFallbackOverlayPdfCss(sharedHtml, htmlWidthPx, htmlHeightPx, pxToPt, isNotes: true);
                        fallbackNotesBytes = await ConvertHtmlToPdfBytesAsync(notesHtml, pageSize, tempDir, baseUri, pageDir);
                    }

                    renderedPages.Add(new RenderedPageData
                    {
                        BasePdfBytes = baseBytes,
                        GroupOverlays = groupOverlays,
                        FallbackAnswersOverlayBytes = fallbackAnswersBytes,
                        FallbackAnswerCropRects = fallbackAnswerCropRects,
                        FallbackTeacherNotesOverlayBytes = fallbackNotesBytes,
                        FallbackNoteCropRects = fallbackNoteCropRects,
                        FilePath = filePath,
                        FallbackAnswerSvgs = fallbackAnswerSvgs,
                        FallbackNoteSvgs = fallbackNoteSvgs,
                        WebLinks = allWebLinks,
                        InternalJumps = internalJumps
                    });
                }

                if (renderedPages.Count == 0) { OnError?.Invoke(this, "No valid pages were rendered."); return; }

                // 2. Merge clean 1:1 base pages into memory first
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

                // 3. Stamp page-canvas SVG icons, tight-cropped overlays, and transparent clickable controls (same model as resbtn links)
                OnProgress?.Invoke(this, 92);
                stage = "stamp interactive controls";
                using (var readMs = new MemoryStream(mergedBytes))
                using (var reader = new PdfReader(readMs))
                using (var outWriter = new PdfWriter(outputPath))
                using (var stampedPdf = new PdfDocument(reader, outWriter))
                {
                    var buttonFont = PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD);
                    var acroFields = EnsureAcroForm(stampedPdf, buttonFont);
                    var cachedButtonSvgs = new Dictionary<string, PdfFormXObject>(StringComparer.OrdinalIgnoreCase);

                    var magenta = new DeviceRgb(207, 0, 92);
                    var blue = new DeviceRgb(41, 103, 179);

                    int totalMerged = stampedPdf.GetNumberOfPages();
                    for (int i = 0; i < renderedPages.Count; i++)
                    {
                        int pageNum = pageStartNumbers[i];
                        if (pageNum < 1 || pageNum > totalMerged) continue;

                        var page = stampedPdf.GetPage(pageNum);
                        if (page == null) continue;

                        var pageRect = page.GetPageSize();
                        var data = renderedPages[i];

                        // A. Stamp verified built-in SVG button icons directly onto the page content stream
                        //    (plain page vector graphics, NOT inside widget AP.N streams and NOT base64)
                        PdfCanvas? svgCanvas = null;
                        var stampedButtonKeys = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var go in data.GroupOverlays)
                        {
                            var grp = go.Group;
                            if (!grp.StampSvgOnCanvas || string.IsNullOrEmpty(grp.IconFilePath))
                                continue;

                            string key = $"{grp.Id}|{grp.LeftPx:0.##}|{grp.TopPx:0.##}|{grp.IconFilePath}";
                            if (!stampedButtonKeys.Add(key))
                                continue;

                            stage = $"stamp button svg page {pageNum} ({grp.Id})";
                            var builtInSvgXObj = LoadOrGetCachedSvgXObject(stampedPdf, grp.IconFilePath, cachedButtonSvgs);
                            if (builtInSvgXObj == null)
                                continue;

                            float btnX = grp.LeftPx * pxToPt;
                            float btnW = Math.Max(16f, grp.WidthPx * pxToPt);
                            float btnH = Math.Max(16f, grp.HeightPx * pxToPt);
                            float btnY = pageRect.GetHeight() - (grp.TopPx + grp.HeightPx) * pxToPt;

                            svgCanvas ??= new PdfCanvas(page.NewContentStreamAfter(), page.GetResources(), stampedPdf);
                            var fitRect = ComputeAspectFitRect(builtInSvgXObj, btnW, btnH);
                            var pageFitRect = new Rectangle(
                                btnX + fitRect.GetX(), btnY + fitRect.GetY(), fitRect.GetWidth(), fitRect.GetHeight());

                            svgCanvas.SaveState();
                            svgCanvas.AddXObjectFittedIntoRectangle(builtInSvgXObj, pageFitRect);
                            svgCanvas.RestoreState();
                        }
                        svgCanvas?.Release();

                        // B. Tight-cropped per-element overlay widgets FIRST (lowest annotation Z-order; NO full-page layer!)
                        var groupBindings = new List<(InteractiveGroupSpec Group, List<string> FieldNames)>();
                        for (int g = 0; g < data.GroupOverlays.Count; g++)
                        {
                            var go = data.GroupOverlays[g];
                            stage = $"add tight group widgets page {pageNum} ({go.Group.Id})";
                            string prefix = $"ov_p{pageNum}_{SanitizeFieldName(go.Group.Id)}_{g}";
                            var fieldNames = AddTightOverlayWidgetsForContent(
                                stampedPdf, page, acroFields, prefix, pageRect,
                                go.OverlayPdfBytes, go.HtmlCropRects, go.Svgs);

                            if (fieldNames.Count > 0)
                                groupBindings.Add((go.Group, fieldNames));
                        }

                        // C. Fallback tight-cropped overlay widgets (only if unbound answers/notes existed)
                        var fallbackAnsFields = new List<string>();
                        if (wantAnswers && (data.FallbackAnswersOverlayBytes != null || data.FallbackAnswerSvgs.Count > 0))
                        {
                            stage = $"add fallback answers widgets page {pageNum}";
                            fallbackAnsFields = AddTightOverlayWidgetsForContent(
                                stampedPdf, page, acroFields, $"ans_ov_p{pageNum}", pageRect,
                                data.FallbackAnswersOverlayBytes, data.FallbackAnswerCropRects, data.FallbackAnswerSvgs);
                        }

                        var fallbackNotesFields = new List<string>();
                        if (includeTeacherNotes && (data.FallbackTeacherNotesOverlayBytes != null || data.FallbackNoteSvgs.Count > 0))
                        {
                            stage = $"add fallback notes widgets page {pageNum}";
                            fallbackNotesFields = AddTightOverlayWidgetsForContent(
                                stampedPdf, page, acroFields, $"notes_ov_p{pageNum}", pageRect,
                                data.FallbackTeacherNotesOverlayBytes, data.FallbackNoteCropRects, data.FallbackNoteSvgs);
                        }

                        // D. Transparent clickable toggle buttons ABOVE overlays (same pattern as resbtn links)
                        for (int g = 0; g < groupBindings.Count; g++)
                        {
                            var (grp, targetFields) = groupBindings[g];
                            stage = $"add button page {pageNum} ({grp.Id})";

                            float btnX = grp.LeftPx * pxToPt;
                            float btnW = Math.Max(16f, grp.WidthPx * pxToPt);
                            float btnH = Math.Max(16f, grp.HeightPx * pxToPt);
                            float btnY = pageRect.GetHeight() - (grp.TopPx + grp.HeightPx) * pxToPt;
                            var btnRect = new Rectangle(btnX, btnY, btnW, btnH);

                            AddTransparentToggleButton(
                                stampedPdf, page, acroFields,
                                $"btn_p{pageNum}_{SanitizeFieldName(grp.Id)}_{g}",
                                btnRect,
                                targetFields);
                        }

                        // E. Fallback top-right buttons ONLY for pages with unbound answers/notes and zero native icons
                        float btnHeight = 24f;
                        float btnMargin = 12f;
                        float cursorRight = pageRect.GetRight() - btnMargin;
                        float btnYTop = pageRect.GetTop() - btnHeight - btnMargin;

                        if (fallbackNotesFields.Count > 0)
                        {
                            float btnWidth = 84f;
                            cursorRight -= btnWidth;
                            AddVisibleToggleButton(
                                stampedPdf, page, acroFields,
                                $"btn_toggle_notes_p{pageNum}", "Notes",
                                new Rectangle(cursorRight, btnYTop, btnWidth, btnHeight),
                                blue, buttonFont, fallbackNotesFields);
                            cursorRight -= 8f;
                        }

                        if (fallbackAnsFields.Count > 0)
                        {
                            float btnWidth = 92f;
                            cursorRight -= btnWidth;
                            AddVisibleToggleButton(
                                stampedPdf, page, acroFields,
                                $"btn_toggle_ans_p{pageNum}", "Answers",
                                new Rectangle(cursorRight, btnYTop, btnWidth, btnHeight),
                                magenta, buttonFont, fallbackAnsFields);
                        }

                        // F. Clickable website links & internal page jumps LAST (always clickable on top)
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

        // -------------------------------------------------------------------------
        // AcroForm, SVG Helpers & Tight-Cropped Interactive Widgets
        // -------------------------------------------------------------------------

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

        private static SvgConverterProperties BuildSvgConverterProperties(string svgFilePath)
        {
            var svgProps = new SvgConverterProperties();
            var dir = Path.GetDirectoryName(svgFilePath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                var normalizedDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                    + Path.DirectorySeparatorChar;
                svgProps.SetBaseUri(new Uri(normalizedDir).AbsoluteUri);
            }
            return svgProps;
        }

        private static bool CanConvertSvgFile(string svgFilePath, Dictionary<string, bool> cache)
        {
            if (cache.TryGetValue(svgFilePath, out bool cached))
                return cached;

            try
            {
                if (!File.Exists(svgFilePath))
                {
                    cache[svgFilePath] = false;
                    return false;
                }

                using var ms = new MemoryStream();
                using var writer = new PdfWriter(ms);
                using var probePdf = new PdfDocument(writer);
                probePdf.AddNewPage();

                var svgProps = BuildSvgConverterProperties(svgFilePath);
                string rawSvg = File.ReadAllText(svgFilePath);
                string sanitized = EnsureSvgXmlns(rawSvg);

                using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(sanitized));
                PdfFormXObject xObj = SvgConverter.ConvertToXObject(svgStream, probePdf, svgProps);
                var bbox = xObj?.GetBBox()?.ToRectangle();
                bool ok = xObj != null && bbox != null && bbox.GetWidth() > 0 && bbox.GetHeight() > 0;
                cache[svgFilePath] = ok;
                return ok;
            }
            catch
            {
                cache[svgFilePath] = false;
                return false;
            }
        }

        private static PdfFormXObject? LoadOrGetCachedSvgXObject(
            PdfDocument pdf,
            string svgFilePath,
            Dictionary<string, PdfFormXObject> cache)
        {
            if (cache.TryGetValue(svgFilePath, out var existing))
                return existing;

            try
            {
                if (!File.Exists(svgFilePath))
                    return null;

                var svgProps = BuildSvgConverterProperties(svgFilePath);
                string rawSvg = File.ReadAllText(svgFilePath);
                string sanitized = EnsureSvgXmlns(rawSvg);

                using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(sanitized));
                PdfFormXObject xObj = SvgConverter.ConvertToXObject(svgStream, pdf, svgProps);
                xObj.MakeIndirect(pdf);
                cache[svgFilePath] = xObj;
                return xObj;
            }
            catch
            {
                return null;
            }
        }

        private List<string> AddTightOverlayWidgetsForContent(
            PdfDocument destPdf,
            PdfPage page,
            PdfArray acroFields,
            string fieldPrefix,
            Rectangle pageRect,
            byte[]? overlayPdfBytes,
            List<Rectangle> htmlCropRects,
            List<SvgOverlay> svgs)
        {
            var createdFieldNames = new List<string>();
            float pageW = pageRect.GetWidth();
            float pageH = pageRect.GetHeight();
            int partIndex = 0;

            // 1. Tight-cropped HTML text/box widgets (one small widget per disjoint element, NOT pageRect)
            if (overlayPdfBytes != null && overlayPdfBytes.Length > 0)
            {
                var cropTargets = htmlCropRects.Count > 0
                    ? MergeOverlappingRects(htmlCropRects.Select(r => ClampRectToPage(r, pageW, pageH)).Where(r => r != null).Cast<Rectangle>().ToList(), gapPt: 2f)
                    : new List<Rectangle> { new Rectangle(0, 0, pageW, pageH) }; // Only when element had zero detectable coordinates

                using var overlayMs = new MemoryStream(overlayPdfBytes);
                using var overlayReader = new PdfReader(overlayMs);
                using var overlayPdf = new PdfDocument(overlayReader);
                if (overlayPdf.GetNumberOfPages() > 0)
                {
                    var srcForm = overlayPdf.GetPage(1).CopyAsFormXObject(destPdf);
                    foreach (var cropRect in cropTargets)
                    {
                        var cropped = new PdfFormXObject(new Rectangle(0, 0, cropRect.GetWidth(), cropRect.GetHeight()));
                        var canvas = new PdfCanvas(cropped, destPdf);
                        // Form XObject BBox naturally clips outside cropRect, and (-cropX, -cropY) aligns content 1:1
                        canvas.AddXObjectAt(srcForm, -cropRect.GetX(), -cropRect.GetY());
                        canvas.Release();
                        cropped.MakeIndirect(destPdf);

                        string fieldName = $"{fieldPrefix}_h{partIndex++}";
                        AddOverlayWidgetField(destPdf, page, acroFields, fieldName, cropRect, cropped, startVisible: false);
                        createdFieldNames.Add(fieldName);
                    }
                }
            }

            // 2. Tight-cropped SVG overlay widgets (strictly sized to each shape + stroke padding)
            if (svgs != null && svgs.Count > 0)
            {
                var svgItems = new List<(Rectangle Rect, SvgOverlay Shape)>();
                foreach (var shape in svgs)
                {
                    float pad = Math.Max(3f, shape.StrokeWidth + 1.5f);
                    var rawRect = new Rectangle(shape.X - pad, shape.Y - pad, shape.W + pad * 2f, shape.H + pad * 2f);
                    var clamped = ClampRectToPage(rawRect, pageW, pageH);
                    if (clamped != null)
                        svgItems.Add((clamped, shape));
                }

                // Group overlapping SVGs from the same button into one tight widget so strokes aren't doubled
                var svgClusters = ClusterOverlappingItems(svgItems, gapPt: 2f);
                foreach (var cluster in svgClusters)
                {
                    var cropRect = cluster.Bounds;
                    var svgXObjCombined = new PdfFormXObject(new Rectangle(0, 0, cropRect.GetWidth(), cropRect.GetHeight()));
                    var canvas = new PdfCanvas(svgXObjCombined, destPdf);

                    foreach (var shape in cluster.Shapes)
                    {
                        float localX = shape.X - cropRect.GetX();
                        float localY = shape.Y - cropRect.GetY();
                        bool drewWithSvgConverter = false;

                        if (!string.IsNullOrWhiteSpace(shape.RawSvgMarkup))
                        {
                            try
                            {
                                using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes(shape.RawSvgMarkup));
                                PdfFormXObject svgXObj = SvgConverter.ConvertToXObject(svgStream, destPdf);
                                canvas.SaveState();
                                canvas.AddXObjectFittedIntoRectangle(svgXObj, new Rectangle(localX, localY, shape.W, shape.H));
                                canvas.RestoreState();
                                drewWithSvgConverter = true;
                            }
                            catch
                            {
                                drewWithSvgConverter = false;
                            }
                        }

                        if (!drewWithSvgConverter && shape.PathDs.Count > 0)
                        {
                            canvas.SaveState();
                            canvas.SetStrokeColor(shape.StrokeColor);
                            canvas.SetLineWidth(shape.StrokeWidth);
                            foreach (var pathD in shape.PathDs)
                                DrawSvgPath(canvas, shape, pathD, -cropRect.GetX(), -cropRect.GetY());
                            canvas.Stroke();
                            canvas.RestoreState();
                        }
                    }

                    canvas.Release();
                    svgXObjCombined.MakeIndirect(destPdf);

                    string fieldName = $"{fieldPrefix}_s{partIndex++}";
                    AddOverlayWidgetField(destPdf, page, acroFields, fieldName, cropRect, svgXObjCombined, startVisible: false);
                    createdFieldNames.Add(fieldName);
                }
            }

            return createdFieldNames;
        }

        private static Rectangle? ClampRectToPage(Rectangle rect, float pageW, float pageH)
        {
            float x1 = Math.Clamp(rect.GetX(), 0f, pageW);
            float y1 = Math.Clamp(rect.GetY(), 0f, pageH);
            float x2 = Math.Clamp(rect.GetX() + rect.GetWidth(), 0f, pageW);
            float y2 = Math.Clamp(rect.GetY() + rect.GetHeight(), 0f, pageH);
            float w = x2 - x1;
            float h = y2 - y1;
            if (w <= 0.5f || h <= 0.5f) return null;
            return new Rectangle(x1, y1, w, h);
        }

        private static bool RectsTouchOrOverlap(Rectangle a, Rectangle b, float gap) =>
            !(a.GetRight() + gap < b.GetLeft() ||
              b.GetRight() + gap < a.GetLeft() ||
              a.GetTop() + gap < b.GetBottom() ||
              b.GetTop() + gap < a.GetBottom());

        private static Rectangle UnionRect(Rectangle a, Rectangle b)
        {
            float x1 = Math.Min(a.GetLeft(), b.GetLeft());
            float y1 = Math.Min(a.GetBottom(), b.GetBottom());
            float x2 = Math.Max(a.GetRight(), b.GetRight());
            float y2 = Math.Max(a.GetTop(), b.GetTop());
            return new Rectangle(x1, y1, x2 - x1, y2 - y1);
        }

        private static List<Rectangle> MergeOverlappingRects(List<Rectangle> rects, float gapPt)
        {
            var merged = new List<Rectangle>(rects);
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < merged.Count && !changed; i++)
                {
                    for (int j = i + 1; j < merged.Count; j++)
                    {
                        if (RectsTouchOrOverlap(merged[i], merged[j], gapPt))
                        {
                            merged[i] = UnionRect(merged[i], merged[j]);
                            merged.RemoveAt(j);
                            changed = true;
                            break;
                        }
                    }
                }
            }
            return merged;
        }

        private static List<(Rectangle Bounds, List<SvgOverlay> Shapes)> ClusterOverlappingItems(
            List<(Rectangle Rect, SvgOverlay Shape)> items,
            float gapPt)
        {
            var clusters = items.Select(it => (Bounds: it.Rect, Shapes: new List<SvgOverlay> { it.Shape })).ToList();
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < clusters.Count && !changed; i++)
                {
                    for (int j = i + 1; j < clusters.Count; j++)
                    {
                        if (RectsTouchOrOverlap(clusters[i].Bounds, clusters[j].Bounds, gapPt))
                        {
                            var combinedShapes = clusters[i].Shapes;
                            combinedShapes.AddRange(clusters[j].Shapes);
                            clusters[i] = (UnionRect(clusters[i].Bounds, clusters[j].Bounds), combinedShapes);
                            clusters.RemoveAt(j);
                            changed = true;
                            break;
                        }
                    }
                }
            }
            return clusters;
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

        private static Rectangle ComputeAspectFitRect(PdfFormXObject xObj, float targetW, float targetH)
        {
            var bbox = xObj.GetBBox()?.ToRectangle();
            if (bbox != null && bbox.GetWidth() > 0 && bbox.GetHeight() > 0)
            {
                float scale = Math.Min(targetW / bbox.GetWidth(), targetH / bbox.GetHeight());
                float drawW = bbox.GetWidth() * scale;
                float drawH = bbox.GetHeight() * scale;
                float drawX = (targetW - drawW) / 2f;
                float drawY = (targetH - drawH) / 2f;
                return new Rectangle(drawX, drawY, drawW, drawH);
            }

            return new Rectangle(0, 0, targetW, targetH);
        }

        private static void AddTransparentToggleButton(
            PdfDocument pdf,
            PdfPage page,
            PdfArray acroFields,
            string fieldName,
            Rectangle rect,
            IReadOnlyList<string> targetOverlayFieldNames)
        {
            var emptyAp = new PdfFormXObject(new Rectangle(0, 0, rect.GetWidth(), rect.GetHeight()));
            emptyAp.MakeIndirect(pdf);

            var widget = new PdfWidgetAnnotation(rect);
            var dict = widget.GetPdfObject();
            dict.MakeIndirect(pdf);

            dict.Put(PdfName.FT, PdfName.Btn);
            dict.Put(PdfName.T, new PdfString(fieldName));
            dict.Put(PdfName.Ff, new PdfNumber(65536)); // PushButton
            dict.Put(PdfName.F, new PdfNumber(4));      // Visible + Print
            dict.Put(PdfName.H, PdfName.I);             // Subtle invert highlight on click
            dict.Put(PdfName.P, page.GetPdfObject().GetIndirectReference());

            var ap = new PdfDictionary();
            ap.Put(PdfName.N, emptyAp.GetPdfObject().GetIndirectReference());
            dict.Put(PdfName.AP, ap);

            AttachToggleJavaScript(pdf, dict, targetOverlayFieldNames);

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
            IReadOnlyList<string> targetOverlayFieldNames)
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

            AttachToggleJavaScript(pdf, dict, targetOverlayFieldNames);

            page.AddAnnotation(widget);
            acroFields.Add(dict.GetIndirectReference());
        }

        private static void AttachToggleJavaScript(
            PdfDocument pdf,
            PdfDictionary widgetDict,
            IReadOnlyList<string> targetOverlayFieldNames)
        {
            if (targetOverlayFieldNames.Count == 0) return;

            string js;
            if (targetOverlayFieldNames.Count == 1)
            {
                js =
                    $"var f = this.getField(\"{targetOverlayFieldNames[0]}\"); " +
                    "if (f) { f.display = (f.display == display.hidden) ? display.visible : display.hidden; }";
            }
            else
            {
                string arrayLiteral = string.Join(",", targetOverlayFieldNames.Select(n => $"\"{n}\""));
                js =
                    $"var names = [{arrayLiteral}]; " +
                    "var show = null; " +
                    "for (var i = 0; i < names.length; i++) { " +
                    "var f = this.getField(names[i]); " +
                    "if (f) { " +
                    "if (show === null) { show = (f.display == display.hidden); } " +
                    "f.display = show ? display.visible : display.hidden; " +
                    "} }";
            }

            var jsAction = PdfAction.CreateJavaScript(js);
            jsAction.GetPdfObject().MakeIndirect(pdf);

            var aa = new PdfDictionary();
            aa.Put(PdfName.U, jsAction.GetPdfObject().GetIndirectReference()); // MouseUp trigger
            widgetDict.Put(PdfName.AA, aa);
        }

        // -------------------------------------------------------------------------
        // HTML -> PDF Rendering & Tight Bounds Detection
        // -------------------------------------------------------------------------

        private async Task<byte[]> ConvertHtmlToPdfBytesAsync(
            string html,
            PageSize pageSize,
            string tempDir,
            string? baseUri,
            string? pageDir)
        {
            var converterProperties = new ConverterProperties();
            converterProperties.SetFontProvider(await BuildFontProviderAsync(html, tempDir, pageDir));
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

        private static string? GetHtmlAttr(string tag, string attrName)
        {
            var m = Regex.Match(tag, $@"\b{Regex.Escape(attrName)}\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static float? TryParseStylePx(string style, string prop)
        {
            var m = Regex.Match(style, $@"(?:^|;)\s*{Regex.Escape(prop)}\s*:\s*(-?[\d\.]+)\s*px", RegexOptions.IgnoreCase);
            return m.Success && TryParseFloat(m.Groups[1].Value, out float v) ? v : null;
        }

        private static (float Tx, float Ty) ParseTranslatePx(string style)
        {
            var tr = Regex.Match(style, @"transform\s*:\s*translate\(\s*(-?[\d\.]+)(?:px)?(?:\s*,\s*(-?[\d\.]+)(?:px)?)?\s*\)", RegexOptions.IgnoreCase);
            if (!tr.Success) return (0f, 0f);
            float tx = TryParseFloat(tr.Groups[1].Value, out float px) ? px : 0f;
            float ty = tr.Groups[2].Success && TryParseFloat(tr.Groups[2].Value, out float py) ? py : 0f;
            return (tx, ty);
        }

        private static string SanitizeFieldName(string name) =>
            Regex.Replace(name ?? "fld", @"[^A-Za-z0-9_]", "_");

        private static string ResolveButtonIconSources(string html, string? pageDir)
        {
            if (string.IsNullOrWhiteSpace(pageDir) || !Directory.Exists(pageDir))
                return html;

            return Regex.Replace(html, @"<img\b[^>]*>", m =>
            {
                string tag = m.Value;
                string cls = GetHtmlAttr(tag, "class") ?? "";
                if (!Regex.IsMatch(cls, @"\b(has2btn|redbtn|hsgbtn)\b", RegexOptions.IgnoreCase))
                    return tag;

                string? src = GetHtmlAttr(tag, "src");
                if (string.IsNullOrWhiteSpace(src) ||
                    src.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                    src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    return tag;

                string? resolved = TryFindLocalAssetPath(src, pageDir);
                if (resolved == null)
                    return tag;

                string fileUri = new Uri(resolved).AbsoluteUri;
                return Regex.Replace(tag, @"\bsrc\s*=\s*[""'][^""']*[""']", $@"src=""{fileUri}""", RegexOptions.IgnoreCase);
            }, RegexOptions.IgnoreCase);
        }

        private static string? TryFindLocalAssetPath(string src, string? pageDir)
        {
            if (string.IsNullOrWhiteSpace(src)) return null;

            src = src.Trim();
            int queryIdx = src.IndexOfAny(new[] { '?', '#' });
            if (queryIdx >= 0) src = src.Substring(0, queryIdx);

            if (src.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var localPath = new Uri(src).LocalPath;
                    return File.Exists(localPath) ? localPath : null;
                }
                catch { return null; }
            }

            if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    src = Uri.UnescapeDataString(new Uri(src).AbsolutePath).TrimStart('/');
                }
                catch { return null; }
            }
            else
            {
                try { src = Uri.UnescapeDataString(src); } catch { }
            }

            if (string.IsNullOrWhiteSpace(pageDir)) return null;

            string rel = src.TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar);
            string fileNameOnly = Path.GetFileName(rel);
            string[] assetFolders = { "images", "IMAGES", "icons", "ICONS", "assets", "Assets" };
            string? dir = Path.GetFullPath(pageDir);

            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(dir); depth++)
            {
                try
                {
                    string candidate = Path.GetFullPath(Path.Combine(dir, rel));
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }

                if (!string.IsNullOrEmpty(fileNameOnly))
                {
                    foreach (var folder in assetFolders)
                    {
                        string inFolder = Path.Combine(dir, folder, fileNameOnly);
                        if (File.Exists(inFolder))
                            return inFolder;
                    }
                }

                dir = Directory.GetParent(dir)?.FullName;
            }

            return null;
        }

        private static List<InteractiveGroupSpec> ParseInteractiveGroups(
            string html,
            bool wantAnswers,
            bool includeTeacherNotes,
            string? pageDir)
        {
            // 1. Index <hsg id="..."> -> all <hastext linkname="..."> children
            var hsgMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (Match hsgMatch in Regex.Matches(html, @"<hsg\b([^>]*)>([\s\S]*?)</hsg>", RegexOptions.IgnoreCase))
            {
                string? hsgId = GetHtmlAttr(hsgMatch.Groups[1].Value, "id");
                if (string.IsNullOrEmpty(hsgId)) continue;

                var links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match ht in Regex.Matches(hsgMatch.Groups[2].Value, @"<hastext\b[^>]*\blinkname\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase))
                    links.Add(ht.Groups[1].Value);

                if (links.Count > 0)
                    hsgMap[hsgId] = links;
            }

            // 2. Collect every visible trigger icon (has2btn, redbtn, hsgbtn), ignoring hideBtn
            var groups = new List<InteractiveGroupSpec>();
            foreach (Match img in Regex.Matches(html, @"<img\b[^>]*>", RegexOptions.IgnoreCase))
            {
                string tag = img.Value;
                string cls = GetHtmlAttr(tag, "class") ?? "";
                var classes = cls.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (classes.Any(c => c.Equals("hideBtn", StringComparison.OrdinalIgnoreCase)))
                    continue;

                bool isHas2 = classes.Any(c => c.Equals("has2btn", StringComparison.OrdinalIgnoreCase));
                bool isRed = classes.Any(c => c.Equals("redbtn", StringComparison.OrdinalIgnoreCase));
                bool isHsg = classes.Any(c => c.Equals("hsgbtn", StringComparison.OrdinalIgnoreCase));
                if (!isHas2 && !isRed && !isHsg)
                    continue;

                string? src = GetHtmlAttr(tag, "src");
                string redAnswerType = GetHtmlAttr(tag, "redanswertype") ?? "";
                bool isNotes = redAnswerType.Equals("teacherNotes", StringComparison.OrdinalIgnoreCase) ||
                               (!string.IsNullOrEmpty(src) && src.Contains("teacherNotes", StringComparison.OrdinalIgnoreCase));

                if (isNotes && !includeTeacherNotes) continue;
                if (!isNotes && !wantAnswers) continue;

                string style = GetHtmlAttr(tag, "style") ?? "";
                float? leftPx = TryParseStylePx(style, "left");
                float? topPx = TryParseStylePx(style, "top");
                if (leftPx is null || topPx is null) continue;

                var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (isHsg)
                {
                    string onclick = GetHtmlAttr(tag, "onclick") ?? "";
                    var mHsg = Regex.Match(onclick, @"CH_toggleHSG\(\s*['""]?([A-Za-z0-9_]+)['""]?\s*\)", RegexOptions.IgnoreCase);
                    string? hsgId = mHsg.Success
                        ? mHsg.Groups[1].Value
                        : GetHtmlAttr(tag, "id")?.Replace("_img", "", StringComparison.OrdinalIgnoreCase);

                    if (!string.IsNullOrEmpty(hsgId) && hsgMap.TryGetValue(hsgId, out var linked))
                        targets.UnionWith(linked);
                }
                else
                {
                    string? linkName = GetHtmlAttr(tag, "linkname") ?? GetHtmlAttr(tag, "id");
                    if (!string.IsNullOrEmpty(linkName))
                        targets.Add(linkName);
                }

                if (targets.Count == 0) continue;

                string? localIconPath = TryFindLocalAssetPath(src ?? "", pageDir);
                bool isSvg = localIconPath != null &&
                             Path.GetExtension(localIconPath).Equals(".svg", StringComparison.OrdinalIgnoreCase);

                float defaultSize = isHsg ? 40f : 28f;
                float? explicitW = TryParseStylePx(style, "width");
                float? explicitH = TryParseStylePx(style, "height");
                if (explicitW is null && TryGetAttr(tag, "width", out float aw) && aw > 0) explicitW = aw;
                if (explicitH is null && TryGetAttr(tag, "height", out float ah) && ah > 0) explicitH = ah;

                float wPx = explicitW ?? defaultSize;
                float hPx = explicitH ?? defaultSize;

                if (isSvg && localIconPath != null && (explicitW is null || explicitH is null))
                {
                    if (TryReadSvgDimensions(localIconPath, out float natW, out float natH))
                    {
                        if (explicitW is null && explicitH is null)
                        {
                            float scale = defaultSize / Math.Max(natW, natH);
                            wPx = natW * scale;
                            hPx = natH * scale;
                        }
                        else if (explicitW is not null)
                        {
                            hPx = explicitW.Value * (natH / natW);
                        }
                        else if (explicitH is not null)
                        {
                            wPx = explicitH.Value * (natW / natH);
                        }
                    }
                }

                groups.Add(new InteractiveGroupSpec
                {
                    Id = GetHtmlAttr(tag, "id") ?? $"grp_{groups.Count}",
                    OriginalImgTag = tag,
                    IconFilePath = localIconPath,
                    IconIsSvg = isSvg,
                    LeftPx = leftPx.Value,
                    TopPx = topPx.Value,
                    WidthPx = wPx,
                    HeightPx = hPx,
                    IsTeacherNotes = isNotes,
                    TargetLinkNames = targets
                });
            }

            return groups;
        }

        private static bool TryReadSvgDimensions(string svgPath, out float width, out float height)
        {
            width = 0f;
            height = 0f;
            try
            {
                string content = File.ReadAllText(svgPath);
                var svgTag = Regex.Match(content, @"<svg\b[^>]*>", RegexOptions.IgnoreCase);
                if (!svgTag.Success) return false;

                var vb = Regex.Match(svgTag.Value, @"\bviewBox=[""']\s*(-?[\d\.]+)[,\s]+(-?[\d\.]+)[,\s]+([\d\.]+)[,\s]+([\d\.]+)\s*[""']", RegexOptions.IgnoreCase);
                if (vb.Success &&
                    TryParseFloat(vb.Groups[3].Value, out float vw) && vw > 0 &&
                    TryParseFloat(vb.Groups[4].Value, out float vh) && vh > 0)
                {
                    width = vw;
                    height = vh;
                    return true;
                }

                if (TryGetAttr(svgTag.Value, "width", out float aw) && aw > 0 &&
                    TryGetAttr(svgTag.Value, "height", out float ah) && ah > 0)
                {
                    width = aw;
                    height = ah;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private static string SetElementHidden(string tag)
        {
            if (Regex.IsMatch(tag, @"\bstyle\s*=\s*[""']", RegexOptions.IgnoreCase))
            {
                return Regex.Replace(
                    tag,
                    @"\bstyle\s*=\s*([""'])([^""']*)\1",
                    sm => $@"style=""{sm.Groups[2].Value}; display: none !important; visibility: hidden !important;""",
                    RegexOptions.IgnoreCase);
            }

            int insertPos = tag.EndsWith("/>", StringComparison.Ordinal) ? tag.Length - 2 : tag.Length - 1;
            return tag.Insert(insertPos, @" style=""display: none !important; visibility: hidden !important;""");
        }

        private static string EnsureElementVisible(string tag, float? widthPx, float? heightPx)
        {
            string updated = Regex.Replace(tag, @"display\s*:\s*none\s*;?", "", RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, @"visibility\s*:\s*hidden\s*;?", "", RegexOptions.IgnoreCase);

            string sizeCss = (widthPx.HasValue && heightPx.HasValue)
                ? $" width: {F(widthPx.Value)}px; height: {F(heightPx.Value)}px;"
                : "";
            string appendCss = $" display: block !important; visibility: visible !important;{sizeCss} z-index: 9999;";

            if (Regex.IsMatch(updated, @"\bstyle\s*=\s*[""']", RegexOptions.IgnoreCase))
            {
                return Regex.Replace(
                    updated,
                    @"\bstyle\s*=\s*([""'])([^""']*)\1",
                    sm => $@"style=""{sm.Groups[2].Value};{appendCss}""",
                    RegexOptions.IgnoreCase);
            }

            int insertPos = updated.EndsWith("/>", StringComparison.Ordinal) ? updated.Length - 2 : updated.Length - 1;
            return updated.Insert(insertPos, $@" style=""{appendCss.Trim()}""");
        }

        private static string BuildBasePageHtml(
            string html,
            List<InteractiveGroupSpec> interactiveGroups,
            bool wantAnswers,
            bool includeTeacherNotes,
            float widthPx,
            float heightPx,
            float pxToPt)
        {
            var groupMap = new Dictionary<string, InteractiveGroupSpec>(StringComparer.Ordinal);
            foreach (var g in interactiveGroups)
            {
                if (!string.IsNullOrEmpty(g.OriginalImgTag))
                    groupMap[g.OriginalImgTag] = g;
            }

            string processed = Regex.Replace(html, @"<img\b[^>]*>", m =>
            {
                string tag = m.Value;
                string cls = GetHtmlAttr(tag, "class") ?? "";
                bool isBtn = Regex.IsMatch(cls, @"\b(has2btn|redbtn|hsgbtn|hideBtn)\b", RegexOptions.IgnoreCase);
                if (!isBtn) return tag;

                if (Regex.IsMatch(cls, @"\bhideBtn\b", RegexOptions.IgnoreCase))
                    return SetElementHidden(tag);

                if (groupMap.TryGetValue(tag, out var grp))
                {
                    // Only hide the HTML <img> when the built-in .svg is confirmed to stamp directly onto the page canvas
                    if (grp.StampSvgOnCanvas)
                        return SetElementHidden(tag);

                    return EnsureElementVisible(tag, grp.WidthPx, grp.HeightPx);
                }

                string? src = GetHtmlAttr(tag, "src");
                string redAnswerType = GetHtmlAttr(tag, "redanswertype") ?? "";
                bool isNotes = redAnswerType.Equals("teacherNotes", StringComparison.OrdinalIgnoreCase) ||
                               (!string.IsNullOrEmpty(src) && src.Contains("teacherNotes", StringComparison.OrdinalIgnoreCase));

                if ((isNotes && !includeTeacherNotes) || (!isNotes && !wantAnswers))
                    return SetElementHidden(tag);

                // Leave unmatched enabled buttons visible just like resbtn links instead of hiding them
                return EnsureElementVisible(tag, null, null);
            }, RegexOptions.IgnoreCase);

            string wPx = widthPx.ToString("0.###", CultureInfo.InvariantCulture);
            string hPx = heightPx.ToString("0.###", CultureInfo.InvariantCulture);
            string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

            var css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {wPx}px !important; height: {hPx}px !important; overflow: hidden !important; background: #fff !important; position: relative !important; }}
    .page-container, #rez {{ position: relative !important; top: 0 !important; left: 0 !important; width: {wPx}px !important; height: {hPx}px !important; margin: 0 !important; padding: 0 !important; transform: none !important; overflow: hidden !important; }}
    .bgcls {{ width: {wPx}px !important; height: {hPx}px !important; top: 0 !important; left: 0 !important; }}
    img.bgcls {{ width: 100% !important; height: 100% !important; display: block !important; }}
    pane.ori, pane.redAnswer, .tbred, .tbnote, hsg, .HSGroupPop {{ display: none !important; visibility: hidden !important; }}
</style>";

            return InjectStyleIntoHead(processed, css);
        }

        private (string? OverlayHtml, List<Rectangle> CropRects, List<SvgOverlay> Svgs) BuildGroupOverlayContent(
            string html,
            InteractiveGroupSpec group,
            float widthPx,
            float heightPx,
            float pageWidthPt,
            float pageHeightPt,
            float pxToPt)
        {
            var paneMatch = Regex.Match(
                html,
                @"(<pane\b[^>]*\bclass\s*=\s*[""'][^""']*\bredAnswer\b[^""']*[""'][^>]*>)([\s\S]*?)(</pane>)",
                RegexOptions.IgnoreCase);

            if (!paneMatch.Success)
                return (null, new List<Rectangle>(), new List<SvgOverlay>());

            string inner = paneMatch.Groups[2].Value;
            var defaultColor = group.IsTeacherNotes ? new DeviceRgb(41, 103, 179) : new DeviceRgb(207, 0, 92);
            var keptHtml = new StringBuilder();
            var cropRects = new List<Rectangle>();
            var groupSvgs = new List<SvgOverlay>();

            foreach (string element in ExtractTopLevelElements(inner))
            {
                bool belongsToGroup = group.TargetLinkNames.Any(link =>
                    Regex.IsMatch(element, $@"\bname\s*=\s*[""']{Regex.Escape(link)}[""']", RegexOptions.IgnoreCase));

                if (!belongsToGroup)
                    continue;

                if (element.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    groupSvgs.AddRange(ExtractSvgOverlaysFromSnippet(element, pageHeightPt, pxToPt, defaultColor));
                }

                // Strip <svg>...</svg> so pdfHTML never dumps mispositioned SVGs at (0, 0)
                string withoutSvg = Regex.Replace(element, @"<svg\b[^>]*>[\s\S]*?</svg>", "", RegexOptions.IgnoreCase).Trim();
                if (HasRenderableHtmlContent(withoutSvg))
                {
                    string visibleSnippet = Regex.Replace(withoutSvg, @"display\s*:\s*none\s*;?", "", RegexOptions.IgnoreCase);
                    keptHtml.Append(visibleSnippet);
                    CollectTightHtmlRects(visibleSnippet, 0f, 0f, widthPx, heightPx, pageWidthPt, pageHeightPt, pxToPt, cropRects);
                }
            }

            if (keptHtml.Length == 0)
                return (null, new List<Rectangle>(), groupSvgs);

            string filteredHtml = html.Substring(0, paneMatch.Groups[2].Index)
                + keptHtml
                + html.Substring(paneMatch.Groups[2].Index + paneMatch.Groups[2].Length);

            string wPx = widthPx.ToString("0.###", CultureInfo.InvariantCulture);
            string hPx = heightPx.ToString("0.###", CultureInfo.InvariantCulture);
            string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

            var css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {wPx}px !important; height: {hPx}px !important; overflow: hidden !important; background: transparent !important; position: relative !important; }}
    .page-container, #rez {{ position: relative !important; top: 0 !important; left: 0 !important; width: {wPx}px !important; height: {hPx}px !important; margin: 0 !important; padding: 0 !important; transform: none !important; overflow: hidden !important; background: transparent !important; }}
    .bgcls, pane.ori, pane.base, hsg, .HSGroupPop, img.has2btn, img.redbtn, img.hsgbtn, .hideBtn, svg {{ display: none !important; visibility: hidden !important; }}
    pane.redAnswer {{ display: block !important; visibility: visible !important; position: absolute !important; top: 0 !important; left: 0 !important; width: 100% !important; height: 100% !important; }}
    .tbred, .tbnote {{ display: block !important; visibility: visible !important; }}
</style>";

            return (InjectStyleIntoHead(filteredHtml, css), cropRects, groupSvgs);
        }

        private static List<Rectangle> ExtractFallbackHtmlCropRects(
            string html,
            bool isNotes,
            float pageWidthPx,
            float pageHeightPx,
            float pageWidthPt,
            float pageHeightPt,
            float pxToPt)
        {
            var paneMatch = Regex.Match(
                html,
                @"<pane\b[^>]*\bclass\s*=\s*[""'][^""']*\bredAnswer\b[^""']*[""'][^>]*>([\s\S]*?)</pane>",
                RegexOptions.IgnoreCase);

            string scope = paneMatch.Success ? paneMatch.Groups[1].Value : html;
            string requiredClass = isNotes ? "tbnote" : "tbred";
            var cropRects = new List<Rectangle>();

            foreach (string element in ExtractTopLevelElements(scope))
            {
                if (!HasClassInHtml(element, requiredClass)) continue;
                string withoutSvg = Regex.Replace(element, @"<svg\b[^>]*>[\s\S]*?</svg>", "", RegexOptions.IgnoreCase).Trim();
                if (!HasRenderableHtmlContent(withoutSvg)) continue;

                CollectTightHtmlRects(withoutSvg, 0f, 0f, pageWidthPx, pageHeightPx, pageWidthPt, pageHeightPt, pxToPt, cropRects);
            }

            return cropRects;
        }

        private static bool HasRenderableHtmlContent(string snippet)
        {
            if (string.IsNullOrWhiteSpace(snippet)) return false;
            if (Regex.IsMatch(snippet, @"<img\b", RegexOptions.IgnoreCase)) return true;

            string text = System.Net.WebUtility.HtmlDecode(Regex.Replace(snippet, @"<[^>]+>", " "));
            return !string.IsNullOrWhiteSpace(text);
        }

        private static void CollectTightHtmlRects(
            string element,
            float parentLeftPx,
            float parentTopPx,
            float pageWidthPx,
            float pageHeightPx,
            float pageWidthPt,
            float pageHeightPt,
            float pxToPt,
            List<Rectangle> output)
        {
            var openMatch = Regex.Match(element, @"^\s*<([A-Za-z][A-Za-z0-9:-]*)\b([^>]*)>", RegexOptions.IgnoreCase);
            if (!openMatch.Success) return;

            string openTag = openMatch.Value;
            string tagName = openMatch.Groups[1].Value;
            string style = GetHtmlAttr(openTag, "style") ?? "";
            var (tx, ty) = ParseTranslatePx(style);

            float? localLeft = TryParseStylePx(style, "left");
            float? localTop = TryParseStylePx(style, "top");
            float absLeftPx = parentLeftPx + (localLeft ?? 0f) + tx;
            float absTopPx = parentTopPx + (localTop ?? 0f) + ty;

            float? widthPx = TryParseStylePx(style, "width");
            float? heightPx = TryParseStylePx(style, "height");
            if (widthPx is null && TryGetAttr(openTag, "width", out float aw) && aw > 0) widthPx = aw;
            if (heightPx is null && TryGetAttr(openTag, "height", out float ah) && ah > 0) heightPx = ah;

            string inner = ExtractInnerHtml(element, tagName, openMatch.Length);

            // If this is a near-full-page wrapper container, recurse into its positioned children
            bool isHugeWrapper = widthPx.HasValue && heightPx.HasValue &&
                                 widthPx.Value >= pageWidthPx * 0.85f &&
                                 heightPx.Value >= pageHeightPx * 0.85f;

            if (isHugeWrapper && !string.IsNullOrWhiteSpace(inner))
            {
                int before = output.Count;
                foreach (string child in ExtractTopLevelElements(inner))
                {
                    if (!HasRenderableHtmlContent(child)) continue;
                    CollectTightHtmlRects(child, absLeftPx, absTopPx, pageWidthPx, pageHeightPx, pageWidthPt, pageHeightPt, pxToPt, output);
                }
                if (output.Count > before) return;
            }

            // If the element itself lacks left/top, check positioned children first
            if ((localLeft is null || localTop is null) && !string.IsNullOrWhiteSpace(inner))
            {
                int before = output.Count;
                foreach (string child in ExtractTopLevelElements(inner))
                {
                    if (!HasRenderableHtmlContent(child)) continue;
                    CollectTightHtmlRects(child, absLeftPx, absTopPx, pageWidthPx, pageHeightPx, pageWidthPt, pageHeightPt, pxToPt, output);
                }
                if (output.Count > before) return;
            }

            if (localLeft is null && localTop is null && parentLeftPx == 0f && parentTopPx == 0f)
                return;

            // Estimate tight bounds when CSS width/height are missing
            float finalW = widthPx ?? 0f;
            float finalH = heightPx ?? 0f;
            if (finalW <= 0f || finalH <= 0f)
            {
                var (estW, estH) = EstimateSnippetSizePx(element, inner, absLeftPx, pageWidthPx);
                if (finalW <= 0f) finalW = estW;
                if (finalH <= 0f) finalH = estH;
            }

            // Small safety margin so descenders, punctuation, and borders aren't clipped
            const float padLeftPt = 4f;
            const float padRightPt = 8f;
            const float padTopPt = 4f;
            const float padBottomPt = 6f;

            float x = absLeftPx * pxToPt - padLeftPt;
            float y = pageHeightPt - ((absTopPx + finalH) * pxToPt) - padBottomPt;
            float w = finalW * pxToPt + padLeftPt + padRightPt;
            float h = finalH * pxToPt + padTopPt + padBottomPt;

            var clamped = ClampRectToPage(new Rectangle(x, y, w, h), pageWidthPt, pageHeightPt);
            if (clamped != null)
                output.Add(clamped);
        }

        private static string ExtractInnerHtml(string element, string tagName, int openEndIndex)
        {
            if (openEndIndex >= element.Length) return "";
            string closeToken = $"</{tagName}";
            int closeIdx = element.LastIndexOf(closeToken, StringComparison.OrdinalIgnoreCase);
            if (closeIdx <= openEndIndex) return "";
            return element.Substring(openEndIndex, closeIdx - openEndIndex);
        }

        private static (float WidthPx, float HeightPx) EstimateSnippetSizePx(
            string fullElement,
            string innerHtml,
            float leftPx,
            float pageWidthPx)
        {
            bool hasImg = Regex.IsMatch(fullElement, @"<img\b", RegexOptions.IgnoreCase);
            float fontSizePx = 14f;
            var fsMatch = Regex.Match(fullElement, @"font-size\s*:\s*([\d\.]+)\s*px", RegexOptions.IgnoreCase);
            if (fsMatch.Success && TryParseFloat(fsMatch.Groups[1].Value, out float parsedFs) && parsedFs > 4f)
                fontSizePx = parsedFs;

            string textWithBreaks = Regex.Replace(innerHtml, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            textWithBreaks = Regex.Replace(textWithBreaks, @"</(?:div|p|li)>", "\n", RegexOptions.IgnoreCase);
            string plain = System.Net.WebUtility.HtmlDecode(Regex.Replace(textWithBreaks, @"<[^>]+>", ""));
            var lines = plain.Split('\n').Select(l => l.TrimEnd()).ToList();

            int maxChars = lines.Count > 0 ? lines.Max(l => l.Length) : 0;
            int lineCount = Math.Max(1, lines.Count(l => l.Length > 0));
            float availableW = Math.Max(48f, pageWidthPx - Math.Max(0f, leftPx));

            float estW = Math.Max(36f, maxChars * fontSizePx * 0.62f + 16f);
            if (estW > availableW)
            {
                int wrapFactor = (int)Math.Ceiling(estW / availableW);
                estW = availableW;
                lineCount = Math.Max(lineCount, wrapFactor);
            }

            float estH = Math.Max(24f, lineCount * fontSizePx * 1.45f + 10f);
            if (hasImg && maxChars == 0)
            {
                estW = Math.Min(availableW, 120f);
                estH = 80f;
            }

            return (estW, estH);
        }

        private static List<string> ExtractTopLevelElements(string html)
        {
            var result = new List<string>();
            var voidTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "img", "br", "hr", "input", "meta", "link", "source", "area", "col", "embed", "param", "track", "wbr"
            };

            var tagRegex = new Regex(@"<(/?)([A-Za-z][A-Za-z0-9:-]*)\b[^>]*?(/?)>", RegexOptions.Singleline);
            int depth = 0;
            int startIdx = -1;

            foreach (Match m in tagRegex.Matches(html))
            {
                bool isClosing = m.Groups[1].Value == "/";
                string tagName = m.Groups[2].Value;
                bool isSelfClosing = m.Groups[3].Value == "/" || voidTags.Contains(tagName);

                if (isClosing)
                {
                    if (depth > 0)
                    {
                        depth--;
                        if (depth == 0 && startIdx >= 0)
                        {
                            result.Add(html.Substring(startIdx, (m.Index + m.Length) - startIdx));
                            startIdx = -1;
                        }
                    }
                }
                else if (isSelfClosing)
                {
                    if (depth == 0)
                        result.Add(m.Value);
                }
                else
                {
                    if (depth == 0)
                        startIdx = m.Index;
                    depth++;
                }
            }

            return result;
        }

        private static string InjectFallbackOverlayPdfCss(string html, float widthPx, float heightPx, float pxToPt, bool isNotes)
        {
            string wPx = widthPx.ToString("0.###", CultureInfo.InvariantCulture);
            string hPx = heightPx.ToString("0.###", CultureInfo.InvariantCulture);
            string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
            string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

            string showSel = isNotes ? ".tbnote" : ".tbred";
            string hideSel = isNotes ? ".tbred" : ".tbnote";

            var css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {wPx}px !important; height: {hPx}px !important; overflow: hidden !important; background: transparent !important; position: relative !important; }}
    .page-container, #rez {{ position: relative !important; top: 0 !important; left: 0 !important; width: {wPx}px !important; height: {hPx}px !important; margin: 0 !important; padding: 0 !important; transform: none !important; overflow: hidden !important; background: transparent !important; }}
    .bgcls, pane.ori, pane.base, hsg, .HSGroupPop, img.has2btn, img.redbtn, img.hsgbtn, .hideBtn, svg, {hideSel} {{ display: none !important; visibility: hidden !important; }}
    pane.redAnswer {{ display: block !important; visibility: visible !important; position: absolute !important; top: 0 !important; left: 0 !important; width: 100% !important; height: 100% !important; }}
    {showSel} {{ display: block !important; visibility: visible !important; }}
</style>";

            return InjectStyleIntoHead(html, css);
        }

        private static string InjectStyleIntoHead(string html, string css)
        {
            if (html.Contains("</head>", StringComparison.OrdinalIgnoreCase))
                return Regex.Replace(html, "</head>", css + "</head>", RegexOptions.IgnoreCase);

            if (html.Contains("<head>", StringComparison.OrdinalIgnoreCase))
                return Regex.Replace(html, "<head>", "<head>" + css, RegexOptions.IgnoreCase);

            return css + html;
        }

        // -------------------------------------------------------------------------
        // Links, Jumps & Bookmarks
        // -------------------------------------------------------------------------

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
                if (Regex.Match(tag, @"\bleft\s*:\s*(-?[\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } l) TryParseFloat(l.Groups[1].Value, out leftPx);
                if (Regex.Match(tag, @"\btop\s*:\s*(-?[\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } t) TryParseFloat(t.Groups[1].Value, out topPx);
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
                if (Regex.Match(style, @"\bleft\s*:\s*(-?[\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } l) TryParseFloat(l.Groups[1].Value, out leftPx);
                if (Regex.Match(style, @"\btop\s*:\s*(-?[\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } t) TryParseFloat(t.Groups[1].Value, out topPx);
                if (Regex.Match(style, @"\bwidth\s*:\s*([\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } w) TryParseFloat(w.Groups[1].Value, out wPx);
                if (Regex.Match(style, @"\bheight\s*:\s*([\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } h) TryParseFloat(h.Groups[1].Value, out hPx);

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

                    if (Regex.Match(styleSource, @"\bleft\s*:\s*(-?[\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } l) TryParseFloat(l.Groups[1].Value, out leftPx);
                    if (Regex.Match(styleSource, @"\btop\s*:\s*(-?[\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } t) TryParseFloat(t.Groups[1].Value, out topPx);
                    if (Regex.Match(styleSource, @"\bwidth\s*:\s*([\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } w) TryParseFloat(w.Groups[1].Value, out wPx);
                    if (Regex.Match(styleSource, @"\bheight\s*:\s*([\d\.]+)\s*px", RegexOptions.IgnoreCase) is { Success: true } h) TryParseFloat(h.Groups[1].Value, out hPx);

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
            var tagMatch = Regex.Match(
                html,
                @"<[^>]*(?:\bid\s*=\s*[""']rez[""']|\bclass\s*=\s*[""'][^""']*\bbgcls\b[^""']*[""'])[^>]*>",
                RegexOptions.IgnoreCase);

            if (tagMatch.Success)
            {
                var wMatch = Regex.Match(tagMatch.Value, @"\bwidth\s*:\s*([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
                var hMatch = Regex.Match(tagMatch.Value, @"\bheight\s*:\s*([\d\.]+)\s*(?:px)?", RegexOptions.IgnoreCase);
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

        // -------------------------------------------------------------------------
        // Built-in SVG Extraction, Sanitization & Fallback Path Drawing
        // -------------------------------------------------------------------------

        private static string EnsureSvgXmlns(string svgMarkup)
        {
            return Regex.Replace(svgMarkup, @"(<svg\b)([^>]*)(>)", m =>
            {
                string attrs = m.Groups[2].Value;
                if (!Regex.IsMatch(attrs, @"\bxmlns\s*=", RegexOptions.IgnoreCase))
                    attrs += @" xmlns=""http://www.w3.org/2000/svg""";
                return m.Groups[1].Value + attrs + m.Groups[3].Value;
            }, RegexOptions.IgnoreCase);
        }

        private static string SanitizeOverlaySvgMarkup(string svgMarkup, float widthPx, float heightPx)
        {
            string withXmlns = EnsureSvgXmlns(svgMarkup);
            return Regex.Replace(withXmlns, @"^(\s*<svg\b)([^>]*)(>)", m =>
            {
                string open = m.Groups[1].Value;
                string attrs = m.Groups[2].Value;
                string close = m.Groups[3].Value;

                if (Regex.IsMatch(attrs, @"\bstyle\s*=\s*[""']", RegexOptions.IgnoreCase))
                {
                    attrs = Regex.Replace(attrs, @"\bstyle\s*=\s*([""'])([^""']*)\1", sm =>
                    {
                        string s = sm.Groups[2].Value;
                        s = Regex.Replace(s, @"(?:position|left|top|right|bottom|display|visibility|z-index|transform)\s*:\s*[^;""']*;?", "", RegexOptions.IgnoreCase).Trim();
                        return string.IsNullOrWhiteSpace(s) ? "" : $@"style=""{s}""";
                    }, RegexOptions.IgnoreCase);
                }

                if (!Regex.IsMatch(attrs, @"\bwidth\s*=", RegexOptions.IgnoreCase))
                    attrs += $@" width=""{F(widthPx)}""";
                if (!Regex.IsMatch(attrs, @"\bheight\s*=", RegexOptions.IgnoreCase))
                    attrs += $@" height=""{F(heightPx)}""";

                return open + attrs + close;
            }, RegexOptions.IgnoreCase);
        }

        private List<SvgOverlay> ExtractSvgOverlaysFromHtml(
            string html,
            string requiredClass,
            float pageHeightPt,
            float pxToPt,
            DeviceRgb defaultColor)
        {
            var paneMatch = Regex.Match(
                html,
                @"<pane\b[^>]*\bclass\s*=\s*[""'][^""']*\bredAnswer\b[^""']*[""'][^>]*>([\s\S]*?)</pane>",
                RegexOptions.IgnoreCase);

            string scope = paneMatch.Success ? paneMatch.Groups[1].Value : html;
            var results = new List<SvgOverlay>();
            foreach (string element in ExtractTopLevelElements(scope))
            {
                if (element.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0)
                    results.AddRange(ExtractSvgOverlaysFromSnippet(element, pageHeightPt, pxToPt, defaultColor, requiredClass));
            }
            return results;
        }

        private List<SvgOverlay> ExtractSvgOverlaysFromSnippet(
            string snippet,
            float pageHeightPt,
            float pxToPt,
            DeviceRgb defaultColor,
            string? requiredClass = null)
        {
            var list = new List<SvgOverlay>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            // Accumulate parent wrapper left/top + transform: translate(...) when an <svg> sits inside a container
            float wrapperLeftPx = 0f, wrapperTopPx = 0f;
            var outerTag = Regex.Match(snippet, @"^\s*<(?!svg\b)[A-Za-z][A-Za-z0-9:-]*\b[^>]*>", RegexOptions.IgnoreCase);
            if (outerTag.Success)
            {
                string outerStyle = GetHtmlAttr(outerTag.Value, "style") ?? "";
                var (wtx, wty) = ParseTranslatePx(outerStyle);
                wrapperLeftPx = (TryParseStylePx(outerStyle, "left") ?? 0f) + wtx;
                wrapperTopPx = (TryParseStylePx(outerStyle, "top") ?? 0f) + wty;
            }

            var svgRegex = new Regex(@"<svg\b(?<tag>[^>]*)>(?<content>[\s\S]*?)</svg>", RegexOptions.IgnoreCase);
            foreach (Match sm in svgRegex.Matches(snippet))
            {
                string tag = sm.Groups["tag"].Value;
                string content = sm.Groups["content"].Value;

                if (!string.IsNullOrEmpty(requiredClass) &&
                    !Regex.IsMatch(tag, $@"\bclass\s*=\s*[""'][^""']*\b{Regex.Escape(requiredClass)}\b", RegexOptions.IgnoreCase))
                    continue;

                string style = GetHtmlAttr(tag, "style") ?? "";
                var (tx, ty) = ParseTranslatePx(style);
                float leftPx = wrapperLeftPx + (TryParseStylePx(style, "left") ?? 0f) + tx;
                float topPx = wrapperTopPx + (TryParseStylePx(style, "top") ?? 0f) + ty;

                float widthPx = TryParseStylePx(style, "width") ?? 0f;
                float heightPx = TryParseStylePx(style, "height") ?? 0f;
                if (widthPx <= 0 && TryGetAttr(tag, "width", out float aw) && aw > 0) widthPx = aw;
                if (heightPx <= 0 && TryGetAttr(tag, "height", out float ah) && ah > 0) heightPx = ah;

                float vbX = 0f, vbY = 0f, vbW = widthPx > 0 ? widthPx : 82f, vbH = heightPx > 0 ? heightPx : 32f;
                var vb = Regex.Match(tag, @"\bviewBox=[""']\s*(-?[\d\.]+)[,\s]+(-?[\d\.]+)[,\s]+([\d\.]+)[,\s]+([\d\.]+)\s*[""']", RegexOptions.IgnoreCase);
                if (vb.Success &&
                    TryParseFloat(vb.Groups[1].Value, out float pvx) &&
                    TryParseFloat(vb.Groups[2].Value, out float pvy) &&
                    TryParseFloat(vb.Groups[3].Value, out float pvw) && pvw > 0 &&
                    TryParseFloat(vb.Groups[4].Value, out float pvh) && pvh > 0)
                {
                    vbX = pvx; vbY = pvy; vbW = pvw; vbH = pvh;
                    if (widthPx <= 0) widthPx = vbW;
                    if (heightPx <= 0) heightPx = vbH;
                }

                if (widthPx <= 0) widthPx = 82f;
                if (heightPx <= 0) heightPx = 32f;

                float x = leftPx * pxToPt;
                float y = pageHeightPt - ((topPx + heightPx) * pxToPt);
                float w = widthPx * pxToPt;
                float h = heightPx * pxToPt;

                string dedupKey = $"{leftPx:0.##}|{topPx:0.##}|{widthPx:0.##}|{heightPx:0.##}|{content}";
                if (!seen.Add(dedupKey))
                    continue;

                list.Add(new SvgOverlay
                {
                    RawSvgMarkup = SanitizeOverlaySvgMarkup(sm.Value, widthPx, heightPx),
                    PathDs = ExtractAllShapePaths(content).ToList(),
                    X = x,
                    Y = y,
                    W = w,
                    H = h,
                    ViewBoxX = vbX,
                    ViewBoxY = vbY,
                    ScaleX = w / vbW,
                    ScaleY = h / vbH,
                    StrokeColor = ParseStrokeColor(content, tag) ?? defaultColor,
                    StrokeWidth = ParseStrokeWidth(content, tag, pxToPt)
                });
            }
            return list;
        }

        private static DeviceRgb? ParseStrokeColor(string svgContent, string svgTag)
        {
            string combined = svgContent + " " + svgTag;
            var hex = Regex.Match(combined, @"\bstroke\s*(?:=|:)\s*[""']?#([0-9A-Fa-f]{6})\b", RegexOptions.IgnoreCase);
            if (hex.Success)
            {
                string h = hex.Groups[1].Value;
                int r = Convert.ToInt32(h.Substring(0, 2), 16);
                int g = Convert.ToInt32(h.Substring(2, 2), 16);
                int b = Convert.ToInt32(h.Substring(4, 2), 16);
                return new DeviceRgb(r, g, b);
            }

            var rgb = Regex.Match(combined, @"\bstroke\s*(?:=|:)\s*[""']?rgb\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)", RegexOptions.IgnoreCase);
            if (rgb.Success &&
                int.TryParse(rgb.Groups[1].Value, out int rr) &&
                int.TryParse(rgb.Groups[2].Value, out int gg) &&
                int.TryParse(rgb.Groups[3].Value, out int bb))
            {
                return new DeviceRgb(rr, gg, bb);
            }

            return null;
        }

        private static float ParseStrokeWidth(string svgContent, string svgTag, float pxToPt)
        {
            string combined = svgContent + " " + svgTag;
            var m = Regex.Match(combined, @"\bstroke-width\s*(?:=|:)\s*[""']?([\d\.]+)", RegexOptions.IgnoreCase);
            if (m.Success && TryParseFloat(m.Groups[1].Value, out float sw) && sw > 0)
                return Math.Clamp(sw * pxToPt, 0.75f, 4f);
            return 1.2f;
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
            var match = Regex.Match(attrs, $@"\b{Regex.Escape(name)}=[""'](-?[\d\.]+)(?:px)?[""']", RegexOptions.IgnoreCase);
            return match.Success && float.TryParse(match.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }

        private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private static void DrawSvgPath(PdfCanvas canvas, SvgOverlay shape, string pathD, float offsetX, float offsetY)
        {
            try
            {
                var matches = Regex.Matches(pathD, @"([a-zA-Z])|([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)");
                float curX = 0f, curY = 0f, startX = 0f, startY = 0f;
                float? lastCX = null, lastCY = null, lastQX = null, lastQY = null;
                bool startNew = true;

                float ToX(float sx) => shape.X + offsetX + (sx - shape.ViewBoxX) * shape.ScaleX;
                float ToY(float sy) => shape.Y + offsetY + shape.H - ((sy - shape.ViewBoxY) * shape.ScaleY);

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

        private async Task<FontProvider> BuildFontProviderAsync(string html, string tempDir, string? pageDir)
        {
            var provider = new DefaultFontProvider(true, true, true);

            if (!string.IsNullOrWhiteSpace(pageDir) && Directory.Exists(pageDir))
            {
                string[] fontDirs =
                {
                    Path.Combine(pageDir, "Fonts"),
                    Path.Combine(pageDir, "FONTS"),
                    Path.GetFullPath(Path.Combine(pageDir, "..", "FONTS")),
                    Path.GetFullPath(Path.Combine(pageDir, "..", "Fonts"))
                };

                foreach (var dir in fontDirs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try { if (Directory.Exists(dir)) provider.AddDirectory(dir); } catch { }
                }
            }

            if (_extractedFontPath != null && File.Exists(_extractedFontPath))
            {
                try { provider.AddFont(_extractedFontPath); } catch { }
                return provider;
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
                    break;
                }
                catch { }
            }

            return provider;
        }

        private async Task<string> ExtractDataUriImagesAsync(string html, string tempDir, int pageIndex)
        {
            // 1. Decode any incoming base64 data URIs from source HTML into temp files for pdfHTML
            foreach (Match match in Regex.Matches(html, @"src=""(data:image/([^;]+);base64,([^""]+))""", RegexOptions.IgnoreCase))
            {
                string ext = match.Groups[2].Value.ToLowerInvariant() switch
                {
                    "svg+xml" => "svg",
                    "jpeg" => "jpg",
                    var other => other
                };

                var filePath = Path.Combine(tempDir, $"img_{pageIndex}_{Guid.NewGuid():N}.{ext}");
                try
                {
                    await File.WriteAllBytesAsync(filePath, Convert.FromBase64String(match.Groups[3].Value));
                    html = html.Replace(match.Groups[1].Value, new Uri(filePath).AbsoluteUri);
                }
                catch { }
            }

            // 2. Decode any incoming plain / URL-encoded SVG data URIs (data:image/svg+xml,...)
            foreach (Match match in Regex.Matches(html, @"src=""(data:image/svg\+xml(?:;[^,]*)?,([^""]+))""", RegexOptions.IgnoreCase))
            {
                string rawPayload = match.Groups[2].Value;
                if (match.Groups[1].Value.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
                    continue;

                var filePath = Path.Combine(tempDir, $"svg_{pageIndex}_{Guid.NewGuid():N}.svg");
                try
                {
                    string decoded = Uri.UnescapeDataString(rawPayload);
                    await File.WriteAllTextAsync(filePath, decoded, Encoding.UTF8);
                    html = html.Replace(match.Groups[1].Value, new Uri(filePath).AbsoluteUri);
                }
                catch { }
            }

            return html;
        }
    }
}
