using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace TikMan.App.Avalonia;

/// <summary>Printing for the device list and the maps. Avalonia has no print API and the native Windows print
/// dialog (System.Windows.Forms) is Windows-only, which would break the single cross-platform build. So instead
/// of driving a printer directly, TikMan renders a print-ready, correctly-oriented PDF and hands it to the OS
/// default handler: on Windows that opens it in the system PDF viewer (Edge/Acrobat), whose <b>standard print
/// dialog</b> (Ctrl+P) carries printer choice AND portrait/landscape — exactly what the user asked for — and the
/// same opener works on macOS (<c>open</c>) and Linux (<c>xdg-open</c>). The orientation is baked into the PDF
/// up front (maps always landscape; the list asks), so the first print is already right.</summary>
public enum PrintOrientation { Portrait, Landscape }

public static class PrintService
{
    // A4 in points (1 pt = 1/72"). PdfSharp sizes pages in points.
    private const double A4Short = 595.28, A4Long = 841.89;
    private const double Margin = 32;
    private const double CellPadX = 4;

    /// <summary>Renders a paginated table to an A4 PDF in the given orientation and returns the file path (in
    /// the temp folder). Columns are sized to their content and scaled to fit the page width; the header row
    /// repeats on every page, and a page-number footer carries the title + timestamp.</summary>
    public static string BuildTablePdf(string title, string generated, IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows, PrintOrientation orientation, string fileStem, bool[]? pinned = null)
    {
        PdfExportFonts.EnsureRegistered();

        double pageW = orientation == PrintOrientation.Landscape ? A4Long : A4Short;
        double pageH = orientation == PrintOrientation.Landscape ? A4Short : A4Long;
        double availW = pageW - 2 * Margin;

        var headerFont = new XFont("Arial", 8, XFontStyleEx.Bold);
        var cellFont = new XFont("Arial", 7.5, XFontStyleEx.Regular);
        var titleFont = new XFont("Arial", 13, XFontStyleEx.Bold);
        var metaFont = new XFont("Arial", 7.5, XFontStyleEx.Italic);
        var footFont = new XFont("Arial", 7, XFontStyleEx.Regular);

        using var doc = new PdfDocument();

        // One throwaway page to get an XGraphics for measuring before the real layout.
        double[] colW = MeasureColumns(doc, headers, rows, headerFont, cellFont, availW, pinned);

        const double headerH = 16, rowH = 13.5, footerH = 18;
        var titleBrush = new XSolidBrush(XColor.FromArgb(255, 20, 20, 20));
        var metaBrush = new XSolidBrush(XColor.FromArgb(255, 120, 120, 120));
        var headFill = new XSolidBrush(XColor.FromArgb(255, 228, 231, 235));
        var zebra = new XSolidBrush(XColor.FromArgb(255, 246, 247, 249));
        var grid = new XPen(XColor.FromArgb(255, 210, 214, 219), 0.5);
        var ink = new XSolidBrush(XColor.FromArgb(255, 40, 40, 40));

        int rowCount = rows.Count;
        int totalPages = CountPages(rowCount, pageH, generated.Length > 0, headerH, rowH, footerH);
        int row = 0, pageNo = 0;
        while (row < rowCount || pageNo == 0)
        {
            pageNo++;
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(pageW);
            page.Height = XUnit.FromPoint(pageH);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawRectangle(XBrushes.White, 0, 0, pageW, pageH);

            double y = Margin;
            if (pageNo == 1)
            {
                gfx.DrawString(title, titleFont, titleBrush, new XRect(Margin, y, availW, 18), XStringFormats.TopLeft);
                y += 18;
                if (generated.Length > 0)
                {
                    gfx.DrawString(generated, metaFont, metaBrush, new XRect(Margin, y, availW, 12), XStringFormats.TopLeft);
                    y += 14;
                }
                y += 4;
            }

            // Column header row (every page).
            gfx.DrawRectangle(headFill, Margin, y, availW, headerH);
            DrawRow(gfx, headers, colW, headerFont, ink, Margin, y, headerH, grid);
            y += headerH;

            // Body rows until the page is full.
            double bottom = pageH - Margin - footerH;
            while (row < rowCount && y + rowH <= bottom)
            {
                if (row % 2 == 1) gfx.DrawRectangle(zebra, Margin, y, availW, rowH);
                DrawRow(gfx, rows[row], colW, cellFont, ink, Margin, y, rowH, grid);
                y += rowH;
                row++;
            }

            // Footer: title + timestamp left, page number right.
            string foot = $"{title}" + (generated.Length > 0 ? $"  ·  {generated}" : "");
            gfx.DrawString(foot, footFont, metaBrush,
                new XRect(Margin, pageH - Margin - 10, availW, 10), XStringFormats.TopLeft);
            gfx.DrawString(PageLabel(pageNo, totalPages), footFont, metaBrush,
                new XRect(Margin, pageH - Margin - 10, availW, 10), XStringFormats.TopRight);

            if (rowCount == 0) break; // empty list still prints a header page
        }

        string dir = Path.Combine(Path.GetTempPath(), "TikMan-print");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{fileStem}-{DateTime.Now:yyyyMMdd-HHmmss}.pdf");
        doc.Save(path);
        return path;
    }

    /// <summary>Counts total pages up front (same pagination as the render loop) so the footer can read
    /// "Page 03/12". Page 1 loses height to the title/stamp block, later pages only to the column header.</summary>
    private static int CountPages(int rowCount, double pageH, bool hasMeta, double headerH, double rowH, double footerH)
    {
        if (rowCount == 0) return 1;
        int r = 0, pages = 0;
        double bottom = pageH - Margin - footerH;
        while (r < rowCount)
        {
            pages++;
            double y = Margin;
            if (pages == 1) { y += 18; if (hasMeta) y += 14; y += 4; }
            y += headerH;
            int before = r;
            while (r < rowCount && y + rowH <= bottom) { y += rowH; r++; }
            if (r == before) break;   // safety: a row too tall for a whole page
        }
        return Math.Max(pages, 1);
    }

    /// <summary>Footer page label: "Page N/T", zero-padded to the width of the total — so a single-digit page in a
    /// multi-page run reads "03/12", but a run of ≤9 pages stays "3/7" (no leading zero).</summary>
    internal static string PageLabel(int page, int total)
    {
        int width = total.ToString().Length;
        var prefix = TikMan.Core.Localization.LocalizationManager.T("Av_PagePrefix");
        return $"{prefix} {page.ToString().PadLeft(width, '0')}/{total}";
    }

    private static double[] MeasureColumns(PdfDocument doc, IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows, XFont headerFont, XFont cellFont, double availW, bool[]? pinned = null)
    {
        // A temporary page purely to obtain an XGraphics for MeasureString; removed before layout.
        var probe = doc.AddPage();
        double[] w;
        using (var g = XGraphics.FromPdfPage(probe))
            w = ComputeColumnWidths(headers, rows, availW, CellPadX,
                (text, isHeader) => g.MeasureString(text, isHeader ? headerFont : cellFont).Width, pinned);
        doc.Pages.Remove(probe);
        return w;
    }

    /// <summary>Column-width allocation, independent of the drawing backend (shared by the PdfSharp PDF export
    /// and the GDI Windows print path – both pass their own <paramref name="measure"/>). Returns per-column
    /// widths INCLUDING 2×<paramref name="pad"/>; the caller draws text inside <c>width − 2·pad</c>.</summary>
    /// <summary><paramref name="pinned"/> (optional) marks the must-read columns by index – passed by the caller
    /// so pinning no longer depends on the header TEXT, which is now localized (a German "Typ" header would never
    /// have matched the English "Type" token). When null, falls back to matching the English column tokens.</summary>
    internal static double[] ComputeColumnWidths(IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows, double availW, double pad, Func<string, bool, double> measure,
        bool[]? pinned = null)
    {
        int n = headers.Count;
        var natural = new double[n];
        for (int c = 0; c < n; c++) natural[c] = measure(headers[c] ?? "", true);
        foreach (var r in rows)
            for (int c = 0; c < n && c < r.Count; c++)
            {
                var cw = measure(OneLine(r[c]), false);
                if (cw > natural[c]) natural[c] = cw;
            }

        var w2 = new double[n];
        double total = 0;
        for (int c = 0; c < n; c++) { w2[c] = natural[c] + 2 * pad; total += w2[c]; }

        // Fits already → spread proportionally so the table fills the page width.
        if (total <= availW)
        {
            double up = total > 0 ? availW / total : 1;
            for (int c = 0; c < n; c++) w2[c] *= up;
            return w2;
        }

        // Over budget (the portrait case). Keep the must-read columns full and share the rest evenly:
        //  • identifier + short category columns (IPv4/IP/MAC/Type/Status) are pinned to their content width,
        //    capped at a fraction of the page so one long value (e.g. "Credentials required") can't dominate;
        //  • the free-text columns (Name/Vendor/Model) split the remaining width EVENLY (water-filling: a short
        //    one takes only what it needs, the long ones share the rest equally → balanced columns).
        //    (The caller already drops low-value columns like OS/Version in portrait before we get here.)
        double minW = Math.Max(24, pad * 6);
        // Pinned columns (IP/MAC/Type/Status) are shown in FULL. The cap is only a pathological-case safety net
        // (a single column can't eat ~half the page); every real Type value – "Credentials required" included –
        // sits well under it, so Type always reads complete and the free-text columns absorb the rest.
        double cap = 0.45 * availW;
        bool[] pin = new bool[n];
        double pinnedW = 0;
        var flex = new List<int>();
        for (int c = 0; c < n; c++)
        {
            if (pinned is not null)
                pin[c] = c < pinned.Length && pinned[c];
            else
            {
                var h = (headers[c] ?? "").Trim();
                pin[c] = h.Equals("IPv4", StringComparison.OrdinalIgnoreCase)
                      || h.Equals("IP", StringComparison.OrdinalIgnoreCase)
                      || h.Equals("IPv6", StringComparison.OrdinalIgnoreCase)
                      || h.Equals("MAC", StringComparison.OrdinalIgnoreCase)
                      || h.Equals("Type", StringComparison.OrdinalIgnoreCase)
                      || h.Equals("Status", StringComparison.OrdinalIgnoreCase);
            }
            // +pad breathing room on the pinned (must-read) columns so a sub-pixel measure/render difference can
            // NEVER ellipsize an IP or a MAC – those must always read in full. Still capped so a long "Credentials
            // required" type can't dominate.
            if (pin[c]) { w2[c] = Math.Min(w2[c] + pad, cap); pinnedW += w2[c]; }
            else flex.Add(c);
        }

        double availFlex = availW - pinnedW;
        if (flex.Count > 0 && availFlex >= flex.Count * minW)
        {
            // Water-fill: a flexible column needing less than an equal share takes just its content width; the
            // remaining width is split equally among the rest, repeated until stable.
            var active = new List<int>(flex);
            double remaining = availFlex;
            while (active.Count > 0)
            {
                double share = remaining / active.Count;
                var settled = active.Where(c => w2[c] <= share).ToList();
                if (settled.Count == 0) { foreach (var c in active) w2[c] = share; break; }
                foreach (var c in settled) { remaining -= w2[c]; active.Remove(c); }
            }
            return w2;
        }

        // Too many columns to honour the pins (very narrow page) → uniform shrink everything.
        double scale = availW / total;
        for (int c = 0; c < n; c++) w2[c] = Math.Max(minW, w2[c] * scale);
        double sum = w2.Sum();
        if (sum > availW) { double kAll = availW / sum; for (int c = 0; c < n; c++) w2[c] *= kAll; }
        return w2;
    }

    private static void DrawRow(XGraphics gfx, IReadOnlyList<string> cells, double[] colW, XFont font,
        XBrush brush, double x0, double y, double h, XPen grid)
    {
        double x = x0;
        for (int c = 0; c < colW.Length; c++)
        {
            double w = colW[c];
            string s = c < cells.Count ? Trim(gfx, OneLine(cells[c]), font, w - 2 * CellPadX) : "";
            gfx.DrawString(s, font, brush, new XRect(x + CellPadX, y, w - 2 * CellPadX, h), XStringFormats.CenterLeft);
            x += w;
        }
        gfx.DrawLine(grid, x0, y + h, x0 + colW.Sum(), y + h);
    }

    private static string OneLine(string? s) => (s ?? "").Replace('\r', ' ').Replace('\n', ' ');

    private static string Trim(XGraphics gfx, string s, XFont font, double maxW)
    {
        if (maxW <= 0) return "";
        if (gfx.MeasureString(s, font).Width <= maxW) return s;
        const string ell = "…";
        while (s.Length > 1 && gfx.MeasureString(s + ell, font).Width > maxW) s = s[..^1];
        return s + ell;
    }

    /// <summary>Hands the PDF to the OS default handler so the user can print it with the standard dialog
    /// (printer + orientation). Windows: shell-open the PDF; macOS: <c>open</c>; Linux: <c>xdg-open</c>.</summary>
    public static void OpenForPrint(string path)
    {
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        else if (OperatingSystem.IsMacOS())
            Process.Start(new ProcessStartInfo("open", $"\"{path}\"") { UseShellExecute = false });
        else
            Process.Start(new ProcessStartInfo("xdg-open", $"\"{path}\"") { UseShellExecute = false });
    }
}
