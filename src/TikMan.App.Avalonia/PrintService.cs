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
        IReadOnlyList<IReadOnlyList<string>> rows, PrintOrientation orientation, string fileStem)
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
        double[] colW = MeasureColumns(doc, headers, rows, headerFont, cellFont, availW);

        const double headerH = 16, rowH = 13.5, footerH = 18;
        var titleBrush = new XSolidBrush(XColor.FromArgb(255, 20, 20, 20));
        var metaBrush = new XSolidBrush(XColor.FromArgb(255, 120, 120, 120));
        var headFill = new XSolidBrush(XColor.FromArgb(255, 228, 231, 235));
        var zebra = new XSolidBrush(XColor.FromArgb(255, 246, 247, 249));
        var grid = new XPen(XColor.FromArgb(255, 210, 214, 219), 0.5);
        var ink = new XSolidBrush(XColor.FromArgb(255, 40, 40, 40));

        int row = 0, pageNo = 0;
        int rowCount = rows.Count;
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
            gfx.DrawString($"Page {pageNo}", footFont, metaBrush,
                new XRect(Margin, pageH - Margin - 10, availW, 10), XStringFormats.TopRight);

            if (rowCount == 0) break; // empty list still prints a header page
        }

        string dir = Path.Combine(Path.GetTempPath(), "TikMan-print");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{fileStem}-{DateTime.Now:yyyyMMdd-HHmmss}.pdf");
        doc.Save(path);
        return path;
    }

    private static double[] MeasureColumns(PdfDocument doc, IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows, XFont headerFont, XFont cellFont, double availW)
    {
        // A temporary page purely to obtain an XGraphics for MeasureString; removed before layout.
        var probe = doc.AddPage();
        double[] natural;
        using (var g = XGraphics.FromPdfPage(probe))
        {
            int cols = headers.Count;
            natural = new double[cols];
            for (int c = 0; c < cols; c++)
                natural[c] = g.MeasureString(headers[c] ?? "", headerFont).Width;
            foreach (var r in rows)
                for (int c = 0; c < cols && c < r.Count; c++)
                {
                    var w = g.MeasureString(OneLine(r[c]), cellFont).Width;
                    if (w > natural[c]) natural[c] = w;
                }
        }
        doc.Pages.Remove(probe);

        int n = natural.Length;
        var w2 = new double[n];
        double total = 0;
        for (int c = 0; c < n; c++) { w2[c] = natural[c] + 2 * CellPadX; total += w2[c]; }

        // Scale to fit the page width (both ways – shrink a wide table, or spread a narrow one so it fills).
        double scale = total > 0 ? availW / total : 1;
        const double minW = 26;
        for (int c = 0; c < n; c++) w2[c] = Math.Max(minW, w2[c] * scale);
        // A second normalise in case the min-width floor pushed the sum back over the page.
        double sum = w2.Sum();
        if (sum > availW) { double k = availW / sum; for (int c = 0; c < n; c++) w2[c] *= k; }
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
