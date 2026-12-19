using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
using iText.Kernel.Pdf.Xobject;

using Color = iText.Kernel.Colors.Color;
using Path = System.IO.Path;
using Rectangle = iText.Kernel.Geom.Rectangle;

namespace BookViewer.Maui.Services;

public sealed class PdfExportService
{
    private const float PxToPt = 0.75f; // 96 CSS px -> 72 PDF pt (exact 1:1)

    private sealed record InteractiveGroup(
        string Id,
        float LeftPx,
        float TopPx,
        float WidthPx,
        float HeightPx,
        HashSet<string> TargetLinkNames);

    private sealed record RenderedPageBundle(
        int PageNumber,
        float WidthPx,
        float HeightPx,
        byte[] BasePdfBytes,
        List<(InteractiveGroup Group, byte[] OverlayPdfBytes)> GroupOverlays,
        byte[]? UnboundAnswersOverlayBytes,
        byte[]? UnboundNotesOverlayBytes);

    /// <summary>
    /// Exports rendered book pages into a single 1:1 interactive PDF where each page preserves
    /// its native canvas dimensions, icons, fonts, and per-button answer/note toggles.
    /// </summary>
    public async Task ExportBookAsPdfAsync(
        IReadOnlyList<(int PageNumber, string Html, string BaseDirectory)> pages,
        string outputPdfPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (pages is null || pages.Count == 0)
            throw new ArgumentException("No pages provided for PDF export.", nameof(pages));

        string stage = "init";
        try
        {
            var renderedPages = new List<RenderedPageBundle>(pages.Count);

            for (int i = 0; i < pages.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (pageNum, rawHtml, baseDir) = pages[i];
                stage = $"parse page {pageNum}";
                progress?.Report($"Rendering page {i + 1} / {pages.Count}...");

                string baseUri = EnsureDirectoryUri(baseDir);
                var (widthPx, heightPx) = ExtractPageDimensions(rawHtml);
                var groups = ParseInteractiveGroups(rawHtml);

                // 1. Render 1:1 base page (with original visible icons, without answers/notes)
                stage = $"render base page {pageNum}";
                string baseHtml = InjectBasePdfCss(rawHtml, widthPx, heightPx, PxToPt);
                byte[] basePdfBytes = RenderSinglePageHtmlToPdfBytes(baseHtml, baseUri, baseDir, widthPx, heightPx, PxToPt);

                // 2. Render each button group's exact 1:1 overlay
                var groupOverlays = new List<(InteractiveGroup, byte[])>();
                var claimedLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var grp in groups)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stage = $"render group {grp.Id} page {pageNum}";

                    string? overlayHtml = BuildGroupOverlayHtml(rawHtml, grp, widthPx, heightPx, PxToPt);
                    if (overlayHtml is null)
                        continue;

                    byte[] overlayBytes = RenderSinglePageHtmlToPdfBytes(overlayHtml, baseUri, baseDir, widthPx, heightPx, PxToPt);
                    groupOverlays.Add((grp, overlayBytes));
                    claimedLinks.UnionWith(grp.TargetLinkNames);
                }

                // 3. Fallback overlays only if a page has answers/notes not bound to any visible button
                byte[]? unboundAnswers = null;
                byte[]? unboundNotes = null;

                if (groupOverlays.Count == 0)
                {
                    if (HasClassInRedAnswer(rawHtml, "tbred"))
                    {
                        stage = $"render fallback answers page {pageNum}";
                        string ansHtml = InjectFallbackOverlayPdfCss(rawHtml, widthPx, heightPx, PxToPt, isNotes: false);
                        unboundAnswers = RenderSinglePageHtmlToPdfBytes(ansHtml, baseUri, baseDir, widthPx, heightPx, PxToPt);
                    }

                    if (HasClassInRedAnswer(rawHtml, "tbnote"))
                    {
                        stage = $"render fallback notes page {pageNum}";
                        string notesHtml = InjectFallbackOverlayPdfCss(rawHtml, widthPx, heightPx, PxToPt, isNotes: true);
                        unboundNotes = RenderSinglePageHtmlToPdfBytes(notesHtml, baseUri, baseDir, widthPx, heightPx, PxToPt);
                    }
                }

                renderedPages.Add(new RenderedPageBundle(
                    pageNum,
                    widthPx,
                    heightPx,
                    basePdfBytes,
                    groupOverlays,
                    unboundAnswers,
                    unboundNotes));
            }

            // 4. Assemble final interactive PDF with Form XObject overlays & clickable button widgets
            stage = "assemble final pdf";
            progress?.Report("Finalizing interactive PDF...");

            string? outDir = Path.GetDirectoryName(outputPdfPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            using var outWriter = new PdfWriter(outputPdfPath);
            using var finalPdf = new PdfDocument(outWriter);

            var acroFields = EnsureAcroFormFieldsArray(finalPdf);
            var buttonFont = PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD);
            Color magenta = new DeviceRgb(207, 0, 92);
            Color blue = new DeviceRgb(41, 103, 179);

            foreach (var bundle in renderedPages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stage = $"stamp page {bundle.PageNumber}";

                using var baseReader = new PdfReader(new MemoryStream(bundle.BasePdfBytes));
                using var baseDoc = new PdfDocument(baseReader);
                baseDoc.CopyPagesTo(1, 1, finalPdf);

                PdfPage page = finalPdf.GetLastPage();
                Rectangle pageRect = page.GetPageSize();

                // A. Add hidden overlay widgets FIRST so clickable buttons always sit above them in Z-order
                var buttonBindings = new List<(InteractiveGroup Group, string OverlayFieldName)>();
                foreach (var (grp, overlayBytes) in bundle.GroupOverlays)
                {
                    string overlayFieldName = $"overlay_p{bundle.PageNumber}_{SanitizeFieldName(grp.Id)}";
                    AddOverlayFieldFromPdf(finalPdf, page, acroFields, overlayFieldName, pageRect, overlayBytes);
                    buttonBindings.Add((grp, overlayFieldName));
                }

                // B. Add transparent clickable buttons directly over the book's original 1:1 icons
                foreach (var (grp, overlayFieldName) in buttonBindings)
                {
                    float btnX = grp.LeftPx * PxToPt;
                    float btnW = Math.Max(18f, grp.WidthPx * PxToPt);
                    float btnH = Math.Max(18f, grp.HeightPx * PxToPt);
                    float btnY = pageRect.GetHeight() - (grp.TopPx + grp.HeightPx) * PxToPt;

                    AddTransparentToggleButton(
                        finalPdf,
                        page,
                        acroFields,
                        $"btn_p{bundle.PageNumber}_{SanitizeFieldName(grp.Id)}",
                        new Rectangle(btnX, btnY, btnW, btnH),
                        overlayFieldName);
                }

                // C. Fallback top-right buttons ONLY if the page had unbound answers/notes without native icons
                float btnHeight = 24f;
                float btnMargin = 12f;
                float cursorRight = pageRect.GetRight() - btnMargin;
                float btnTopY = pageRect.GetTop() - btnHeight - btnMargin;

                if (bundle.UnboundNotesOverlayBytes is not null)
                {
                    string notesField = $"overlay_notes_p{bundle.PageNumber}";
                    AddOverlayFieldFromPdf(finalPdf, page, acroFields, notesField, pageRect, bundle.UnboundNotesOverlayBytes);

                    float btnWidth = 84f;
                    cursorRight -= btnWidth;
                    AddVisibleToggleButton(
                        finalPdf, page, acroFields,
                        $"btn_notes_p{bundle.PageNumber}", "Notes",
                        new Rectangle(cursorRight, btnTopY, btnWidth, btnHeight),
                        blue, buttonFont, notesField);
                    cursorRight -= 8f;
                }

                if (bundle.UnboundAnswersOverlayBytes is not null)
                {
                    string ansField = $"overlay_ans_p{bundle.PageNumber}";
                    AddOverlayFieldFromPdf(finalPdf, page, acroFields, ansField, pageRect, bundle.UnboundAnswersOverlayBytes);

                    float btnWidth = 92f;
                    cursorRight -= btnWidth;
                    AddVisibleToggleButton(
                        finalPdf, page, acroFields,
                        $"btn_ans_p{bundle.PageNumber}", "Answers",
                        new Rectangle(cursorRight, btnTopY, btnWidth, btnHeight),
                        magenta, buttonFont, ansField);
                }
            }

            finalPdf.Close();
            progress?.Report("PDF export complete.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"PDF export failed during '{stage}': {ex.Message}", ex);
        }

        await Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Per-page HTML parsing (dimensions + button-to-target bindings)
    // -------------------------------------------------------------------------

    private static (float WidthPx, float HeightPx) ExtractPageDimensions(string html)
    {
        var m = Regex.Match(
            html,
            @"(?:id\s*=\s*[""']rez[""']|class\s*=\s*[""'][^""']*\bbgcls\b[^""']*[""'])[^>]*style\s*=\s*[""']([^""']*)[""']",
            RegexOptions.IgnoreCase);

        if (m.Success)
        {
            float? w = TryParseCssPx(m.Groups[1].Value, "width");
            float? h = TryParseCssPx(m.Groups[1].Value, "height");
            if (w is > 0 && h is > 0)
                return (w.Value, h.Value);
        }

        return (1024f, 1344f);
    }

    private static List<InteractiveGroup> ParseInteractiveGroups(string html)
    {
        // 1. Map <hsg id="hsg_3_1"> -> all <hastext linkname="..."> children
        var hsgMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (Match hsgMatch in Regex.Matches(html, @"<hsg\b([^>]*)>(.*?)</hsg>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            string? hsgId = GetAttr(hsgMatch.Groups[1].Value, "id");
            if (string.IsNullOrEmpty(hsgId))
                continue;

            var links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match ht in Regex.Matches(hsgMatch.Groups[2].Value, @"<hastext\b[^>]*\blinkname\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase))
                links.Add(ht.Groups[1].Value);

            if (links.Count > 0)
                hsgMap[hsgId] = links;
        }

        // 2. Parse every visible interactive icon (has2btn, redbtn, hsgbtn), ignoring hideBtn
        var groups = new List<InteractiveGroup>();
        foreach (Match img in Regex.Matches(html, @"<img\b[^>]*>", RegexOptions.IgnoreCase))
        {
            string tag = img.Value;
            string cls = GetAttr(tag, "class") ?? "";
            var classes = cls.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (classes.Any(c => c.Equals("hideBtn", StringComparison.OrdinalIgnoreCase)))
                continue;

            bool isHas2 = classes.Any(c => c.Equals("has2btn", StringComparison.OrdinalIgnoreCase));
            bool isRed = classes.Any(c => c.Equals("redbtn", StringComparison.OrdinalIgnoreCase));
            bool isHsg = classes.Any(c => c.Equals("hsgbtn", StringComparison.OrdinalIgnoreCase));
            if (!isHas2 && !isRed && !isHsg)
                continue;

            string style = GetAttr(tag, "style") ?? "";
            float? left = TryParseCssPx(style, "left");
            float? top = TryParseCssPx(style, "top");
            if (left is null || top is null)
                continue;

            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (isHsg)
            {
                string onclick = GetAttr(tag, "onclick") ?? "";
                var mHsg = Regex.Match(onclick, @"CH_toggleHSG\(\s*['""]?([A-Za-z0-9_]+)['""]?\s*\)", RegexOptions.IgnoreCase);
                string? hsgId = mHsg.Success
                    ? mHsg.Groups[1].Value
                    : GetAttr(tag, "id")?.Replace("_img", "", StringComparison.OrdinalIgnoreCase);

                if (!string.IsNullOrEmpty(hsgId) && hsgMap.TryGetValue(hsgId, out var linked))
                    targets.UnionWith(linked);
            }
            else
            {
                string? linkName = GetAttr(tag, "linkname") ?? GetAttr(tag, "id");
                if (!string.IsNullOrEmpty(linkName))
                    targets.Add(linkName);
            }

            if (targets.Count == 0)
                continue;

            float defaultSize = isHsg ? 40f : 28f;
            float w = TryParseCssPx(style, "width") ?? TryParseNumericAttr(tag, "width") ?? defaultSize;
            float h = TryParseCssPx(style, "height") ?? TryParseNumericAttr(tag, "height") ?? defaultSize;
            string id = GetAttr(tag, "id") ?? $"grp_{groups.Count}";

            groups.Add(new InteractiveGroup(id, left.Value, top.Value, w, h, targets));
        }

        return groups;
    }

    private static bool HasClassInRedAnswer(string html, string className)
    {
        var paneMatch = Regex.Match(
            html,
            @"<pane\b[^>]*\bclass\s*=\s*[""'][^""']*\bredAnswer\b[^""']*[""'][^>]*>(.*?)</pane>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (!paneMatch.Success)
            return false;

        return Regex.IsMatch(
            paneMatch.Groups[1].Value,
            $@"\bclass\s*=\s*[""'][^""']*\b{Regex.Escape(className)}\b",
            RegexOptions.IgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 1:1 CSS Injection & Overlay HTML Construction
    // -------------------------------------------------------------------------

    private static string InjectBasePdfCss(string html, float widthPx, float heightPx, float pxToPt)
    {
        string wPx = widthPx.ToString("0.###", CultureInfo.InvariantCulture);
        string hPx = heightPx.ToString("0.###", CultureInfo.InvariantCulture);
        string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
        string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

        string css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {wPx}px !important; height: {hPx}px !important; overflow: hidden !important; background: #fff !important; position: relative !important; }}
    .page-container, #rez {{ position: relative !important; top: 0 !important; left: 0 !important; width: {wPx}px !important; height: {hPx}px !important; margin: 0 !important; padding: 0 !important; transform: none !important; overflow: hidden !important; }}
    .bgcls {{ width: {wPx}px !important; height: {hPx}px !important; top: 0 !important; left: 0 !important; }}
    img.bgcls {{ width: 100% !important; height: 100% !important; display: block !important; }}
    pane.ori, pane.redAnswer, .tbred, .tbnote, hsg, .HSGroupPop, .hideBtn {{ display: none !important; visibility: hidden !important; }}
    img.has2btn:not(.hideBtn), img.redbtn:not(.hideBtn), img.hsgbtn:not(.hideBtn) {{ display: block !important; visibility: visible !important; }}
</style>";

        return InjectStyleIntoHead(html, css);
    }

    private static string? BuildGroupOverlayHtml(string html, InteractiveGroup group, float widthPx, float heightPx, float pxToPt)
    {
        var paneMatch = Regex.Match(
            html,
            @"(<pane\b[^>]*\bclass\s*=\s*[""'][^""']*\bredAnswer\b[^""']*[""'][^>]*>)(.*?)(</pane>)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (!paneMatch.Success)
            return null;

        string inner = paneMatch.Groups[2].Value;
        var kept = new StringBuilder();

        foreach (Match el in Regex.Matches(inner, @"<(div|svg|span|p)\b[^>]*>.*?</\1>|<img\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            string snippet = el.Value;
            bool belongsToGroup = group.TargetLinkNames.Any(link =>
                Regex.IsMatch(snippet, $@"\bname\s*=\s*[""']{Regex.Escape(link)}[""']", RegexOptions.IgnoreCase));

            if (!belongsToGroup)
                continue;

            string visibleSnippet = Regex.Replace(snippet, @"display\s*:\s*none\s*;?", "", RegexOptions.IgnoreCase);
            kept.Append(visibleSnippet);
        }

        if (kept.Length == 0)
            return null;

        string filteredHtml = html.Substring(0, paneMatch.Groups[2].Index)
            + kept
            + html.Substring(paneMatch.Groups[2].Index + paneMatch.Groups[2].Length);

        string wPx = widthPx.ToString("0.###", CultureInfo.InvariantCulture);
        string hPx = heightPx.ToString("0.###", CultureInfo.InvariantCulture);
        string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
        string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

        string css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {wPx}px !important; height: {hPx}px !important; overflow: hidden !important; background: transparent !important; position: relative !important; }}
    .page-container, #rez {{ position: relative !important; top: 0 !important; left: 0 !important; width: {wPx}px !important; height: {hPx}px !important; margin: 0 !important; padding: 0 !important; transform: none !important; overflow: hidden !important; background: transparent !important; }}
    .bgcls, pane.ori, pane.base, hsg, .HSGroupPop, img.has2btn, img.redbtn, img.hsgbtn {{ display: none !important; visibility: hidden !important; }}
    pane.redAnswer {{ display: block !important; visibility: visible !important; position: absolute !important; top: 0 !important; left: 0 !important; width: 100% !important; height: 100% !important; }}
    .tbred, .tbnote {{ display: block !important; visibility: visible !important; }}
</style>";

        return InjectStyleIntoHead(filteredHtml, css);
    }

    private static string InjectFallbackOverlayPdfCss(string html, float widthPx, float heightPx, float pxToPt, bool isNotes)
    {
        string wPx = widthPx.ToString("0.###", CultureInfo.InvariantCulture);
        string hPx = heightPx.ToString("0.###", CultureInfo.InvariantCulture);
        string wPt = (widthPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);
        string hPt = (heightPx * pxToPt).ToString("0.###", CultureInfo.InvariantCulture);

        string showSel = isNotes ? ".tbnote" : ".tbred";
        string hideSel = isNotes ? ".tbred" : ".tbnote";

        string css = $@"
<style>
    @page {{ size: {wPt}pt {hPt}pt; margin: 0 !important; }}
    html, body {{ margin: 0 !important; padding: 0 !important; width: {wPx}px !important; height: {hPx}px !important; overflow: hidden !important; background: transparent !important; position: relative !important; }}
    .page-container, #rez {{ position: relative !important; top: 0 !important; left: 0 !important; width: {wPx}px !important; height: {hPx}px !important; margin: 0 !important; padding: 0 !important; transform: none !important; overflow: hidden !important; background: transparent !important; }}
    .bgcls, pane.ori, pane.base, hsg, .HSGroupPop, img.has2btn, img.redbtn, img.hsgbtn, {hideSel} {{ display: none !important; visibility: hidden !important; }}
    pane.redAnswer {{ display: block !important; visibility: visible !important; position: absolute !important; top: 0 !important; left: 0 !important; width: 100% !important; height: 100% !important; }}
    {showSel} {{ display: block !important; visibility: visible !important; }}
</style>";

        return InjectStyleIntoHead(html, css);
    }

    private static string InjectStyleIntoHead(string html, string styleBlock)
    {
        if (html.Contains("</head>", StringComparison.OrdinalIgnoreCase))
            return Regex.Replace(html, "</head>", styleBlock + "</head>", RegexOptions.IgnoreCase);

        if (html.Contains("<head>", StringComparison.OrdinalIgnoreCase))
            return Regex.Replace(html, "<head>", "<head>" + styleBlock, RegexOptions.IgnoreCase);

        return styleBlock + html;
    }

    // -------------------------------------------------------------------------
    // HTML -> single-page PDF rendering
    // -------------------------------------------------------------------------

    private static byte[] RenderSinglePageHtmlToPdfBytes(
        string html,
        string baseUri,
        string baseDir,
        float widthPx,
        float heightPx,
        float pxToPt)
    {
        using var ms = new MemoryStream();
        var writer = new PdfWriter(ms);
        writer.SetCloseStream(false);

        using (var pdf = new PdfDocument(writer))
        {
            pdf.SetDefaultPageSize(new PageSize(widthPx * pxToPt, heightPx * pxToPt));

            var fontProvider = new DefaultFontProvider(true, true, true);
            RegisterBookFontDirectories(fontProvider, baseDir);

            var props = new ConverterProperties()
                .SetBaseUri(baseUri)
                .SetFontProvider(fontProvider);

            HtmlConverter.ConvertToPdf(html, pdf, props);
        }

        return ms.ToArray();
    }

    private static void RegisterBookFontDirectories(DefaultFontProvider fontProvider, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
            return;

        string[] candidates =
        {
            Path.Combine(baseDir, "Fonts"),
            Path.Combine(baseDir, "FONTS"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "FONTS")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "Fonts"))
        };

        foreach (string dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(dir))
                fontProvider.AddDirectory(dir);
        }
    }

    // -------------------------------------------------------------------------
    // PDF AcroForm / Interactive Widget Helpers
    // -------------------------------------------------------------------------

    private static PdfArray EnsureAcroFormFieldsArray(PdfDocument pdf)
    {
        var catalog = pdf.GetCatalog().GetPdfObject();
        var acroForm = catalog.GetAsDictionary(PdfName.AcroForm);
        if (acroForm is null)
        {
            acroForm = new PdfDictionary();
            acroForm.MakeIndirect(pdf);
            catalog.Put(PdfName.AcroForm, acroForm);
        }

        var fields = acroForm.GetAsArray(PdfName.Fields);
        if (fields is null)
        {
            fields = new PdfArray();
            acroForm.Put(PdfName.Fields, fields);
        }

        acroForm.Put(PdfName.NeedAppearances, PdfBoolean.FALSE);
        return fields;
    }

    private static void AddOverlayFieldFromPdf(
        PdfDocument targetPdf,
        PdfPage page,
        PdfArray acroFields,
        string fieldName,
        Rectangle pageRect,
        byte[] overlayPdfBytes)
    {
        using var overlayReader = new PdfReader(new MemoryStream(overlayPdfBytes));
        using var overlayDoc = new PdfDocument(overlayReader);

        PdfFormXObject overlayXObj = overlayDoc.GetFirstPage().CopyAsFormXObject(targetPdf);
        overlayXObj.MakeIndirect(targetPdf);

        var widget = new PdfWidgetAnnotation(pageRect);
        var dict = widget.GetPdfObject();
        dict.MakeIndirect(targetPdf);

        dict.Put(PdfName.FT, PdfName.Btn);
        dict.Put(PdfName.T, new PdfString(fieldName));
        dict.Put(PdfName.Ff, new PdfNumber(65536 | 1)); // PushButton + ReadOnly
        dict.Put(PdfName.F, new PdfNumber(2));          // Hidden initially
        dict.Put(PdfName.P, page.GetPdfObject().GetIndirectReference());

        var ap = new PdfDictionary();
        ap.Put(PdfName.N, overlayXObj.GetPdfObject().GetIndirectReference());
        dict.Put(PdfName.AP, ap);

        page.AddAnnotation(widget);
        acroFields.Add(dict.GetIndirectReference());
    }

    private static void AddTransparentToggleButton(
        PdfDocument pdf,
        PdfPage page,
        PdfArray acroFields,
        string fieldName,
        Rectangle rect,
        string targetOverlayFieldName)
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

        AttachToggleJavaScript(pdf, dict, targetOverlayFieldName);

        page.AddAnnotation(widget);
        acroFields.Add(dict.GetIndirectReference());
    }

    private static void AddVisibleToggleButton(
        PdfDocument pdf,
        PdfPage page,
        PdfArray acroFields,
        string fieldName,
        string label,
        Rectangle rect,
        Color bgColor,
        PdfFont font,
        string targetOverlayFieldName)
    {
        float w = rect.GetWidth();
        float h = rect.GetHeight();

        var normalAp = new PdfFormXObject(new Rectangle(0, 0, w, h));
        normalAp.MakeIndirect(pdf);

        var canvas = new PdfCanvas(normalAp, pdf);
        canvas.SaveState();
        canvas.SetFillColor(bgColor);
        canvas.RoundRectangle(0, 0, w, h, 4f);
        canvas.Fill();

        float fontSize = 11f;
        float textWidth = font.GetWidth(label, fontSize);
        float textX = Math.Max(4f, (w - textWidth) / 2f);
        float textY = (h - fontSize) / 2f + 1.5f;

        canvas.BeginText();
        canvas.SetFillColor(ColorConstants.WHITE);
        canvas.SetFontAndSize(font, fontSize);
        canvas.MoveText(textX, textY);
        canvas.ShowText(label);
        canvas.EndText();
        canvas.RestoreState();

        var widget = new PdfWidgetAnnotation(rect);
        var dict = widget.GetPdfObject();
        dict.MakeIndirect(pdf);

        dict.Put(PdfName.FT, PdfName.Btn);
        dict.Put(PdfName.T, new PdfString(fieldName));
        dict.Put(PdfName.Ff, new PdfNumber(65536)); // PushButton
        dict.Put(PdfName.F, new PdfNumber(4));      // Visible + Print
        dict.Put(PdfName.H, PdfName.P);             // Push highlight
        dict.Put(PdfName.P, page.GetPdfObject().GetIndirectReference());

        var ap = new PdfDictionary();
        ap.Put(PdfName.N, normalAp.GetPdfObject().GetIndirectReference());
        dict.Put(PdfName.AP, ap);

        AttachToggleJavaScript(pdf, dict, targetOverlayFieldName);

        page.AddAnnotation(widget);
        acroFields.Add(dict.GetIndirectReference());
    }

    private static void AttachToggleJavaScript(PdfDocument pdf, PdfDictionary widgetDict, string targetOverlayFieldName)
    {
        string js =
            $"var f = this.getField(\"{targetOverlayFieldName}\"); " +
            "if (f) { f.display = (f.display == display.hidden) ? display.visible : display.hidden; }";

        var jsAction = PdfAction.CreateJavaScript(js);
        jsAction.GetPdfObject().MakeIndirect(pdf);

        var aa = new PdfDictionary();
        aa.Put(PdfName.U, jsAction.GetPdfObject().GetIndirectReference());
        widgetDict.Put(PdfName.AA, aa);
    }

    // -------------------------------------------------------------------------
    // Utility helpers
    // -------------------------------------------------------------------------

    private static string EnsureDirectoryUri(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return string.Empty;

        string full = Path.GetFullPath(dir);
        if (!full.EndsWith(Path.DirectorySeparatorChar))
            full += Path.DirectorySeparatorChar;

        return new Uri(full).AbsoluteUri;
    }

    private static float? TryParseCssPx(string style, string prop)
    {
        var m = Regex.Match(
            style,
            $@"(?:^|;)\s*{prop}\s*:\s*(-?\d+(?:\.\d+)?)px",
            RegexOptions.IgnoreCase);

        return m.Success && float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
            ? v
            : null;
    }

    private static float? TryParseNumericAttr(string tag, string attrName)
    {
        string? raw = GetAttr(tag, attrName);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        raw = raw.Replace("px", "", StringComparison.OrdinalIgnoreCase).Trim();
        return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : null;
    }

    private static string? GetAttr(string tag, string attrName)
    {
        var m = Regex.Match(tag, $@"\b{attrName}\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string SanitizeFieldName(string name)
        => Regex.Replace(name, @"[^A-Za-z0-9_]", "_");
}
