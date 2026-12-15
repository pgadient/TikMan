using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TikMan.App.Avalonia;

/// <summary>Native Windows printing: the OS print dialog (comdlg32 <c>PrintDlg</c>) plus a GDI
/// <see cref="PrintDocument"/> that draws the content straight to the chosen printer – so a Windows user gets
/// the standard printer/orientation/copies dialog in-app, without the PDF-in-a-viewer detour. Windows-only by
/// design (<see cref="OperatingSystem.IsWindows"/> guards every call site); on Linux/macOS the PDF path is used
/// instead, where the system viewer already presents a native print dialog.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsPrint
{
    // Geometry is in the printer's default page unit (Display = 1/100 inch); fonts are in points and GDI maps
    // them onto that unit, MeasureString reports back in the same unit, so column widths stay consistent.
    private const float Pad = 5f;          // ~0.05"
    private const float HeaderH = 18f;
    private const float RowH = 15f;
    private const float FooterH = 22f;

    /// <summary>Shows the print dialog and prints the device table, paginated with a repeating column header and a
    /// "Page N/T" footer. <paramref name="columnsFor"/> returns the columns for the chosen orientation (so the
    /// caller can drop low-value columns like OS/Version in portrait). Returns false if the user cancelled.</summary>
    public static bool PrintTable(IntPtr owner, string title, string stamp,
        Func<bool, (IReadOnlyList<string> headers, bool[] pinned, IReadOnlyList<IReadOnlyList<string>> rows)> columnsFor)
    {
        using var titleFont = new Font("Arial", 13, FontStyle.Bold);
        using var metaFont = new Font("Arial", 7.5f, FontStyle.Italic);
        using var headerFont = new Font("Arial", 8, FontStyle.Bold);
        using var cellFont = new Font("Arial", 7.5f, FontStyle.Regular);
        using var footFont = new Font("Arial", 7, FontStyle.Regular);
        using var titleBrush = new SolidBrush(Color.FromArgb(20, 20, 20));
        using var metaBrush = new SolidBrush(Color.FromArgb(120, 120, 120));
        using var inkBrush = new SolidBrush(Color.FromArgb(40, 40, 40));
        using var headFill = new SolidBrush(Color.FromArgb(228, 231, 235));
        using var zebra = new SolidBrush(Color.FromArgb(246, 247, 249));
        using var gridPen = new Pen(Color.FromArgb(210, 214, 219), 0.6f);
        using var leftTop = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near };
        using var rightTop = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Near };
        using var cellFmt = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };

        using var doc = new PrintDocument { DocumentName = title };
        doc.DefaultPageSettings.Margins = new Margins(50, 50, 50, 50);

        if (!ShowPrintDialog(owner, doc)) return false;

        // Orientation is now fixed (from the dialog) → pick the column set and measure/paginate up front so the
        // footer can say "Page N/T".
        var (headers, pinned, rows) = columnsFor(doc.DefaultPageSettings.Landscape);
        int totalPages;
        using (doc.PrinterSettings.CreateMeasurementGraphics())  // ensures the printer's page bounds are resolved
        {
            var b = doc.DefaultPageSettings.Bounds;
            var m = doc.DefaultPageSettings.Margins;
            totalPages = CountPages(rows.Count, m.Top, b.Height - m.Bottom, stamp.Length > 0);
        }

        // ⚠️ Column widths are measured lazily with the REAL print Graphics (e.Graphics) on the first page, NOT a
        // CreateMeasurementGraphics – those two can measure a hair differently, which made a pinned IP/MAC come
        // out a touch too narrow and ellipsize. Measuring with the graphics we actually draw on keeps them full.
        double[]? colW = null;
        int rowIdx = 0, pageNo = 0;
        doc.PrintPage += (_, e) =>
        {
            var g = e.Graphics!;
            var mb = e.MarginBounds;
            colW ??= PrintService.ComputeColumnWidths(headers, rows, mb.Width, Pad,
                (t, isHeader) => g.MeasureString(string.IsNullOrEmpty(t) ? " " : t, isHeader ? headerFont : cellFont).Width, pinned);
            float sumW = (float)colW.Sum();
            pageNo++;
            float x0 = mb.Left, y = mb.Top;
            if (pageNo == 1)
            {
                g.DrawString(title, titleFont, titleBrush, new RectangleF(x0, y, mb.Width, 20), leftTop);
                y += 20;
                if (!string.IsNullOrEmpty(stamp)) { g.DrawString(stamp, metaFont, metaBrush, new RectangleF(x0, y, mb.Width, 13), leftTop); y += 15; }
                y += 4;
            }

            // Column header (every page).
            g.FillRectangle(headFill, x0, y, sumW, HeaderH);
            DrawRow(g, headers, colW, headerFont, inkBrush, x0, y, HeaderH, gridPen, cellFmt);
            y += HeaderH;

            // Body until the page is full.
            float bottom = mb.Bottom - FooterH;
            while (rowIdx < rows.Count && y + RowH <= bottom)
            {
                if (rowIdx % 2 == 1) g.FillRectangle(zebra, x0, y, sumW, RowH);
                DrawRow(g, rows[rowIdx], colW, cellFont, inkBrush, x0, y, RowH, gridPen, cellFmt);
                y += RowH; rowIdx++;
            }

            string foot = title + (string.IsNullOrEmpty(stamp) ? "" : "  ·  " + stamp);
            g.DrawString(foot, footFont, metaBrush, new RectangleF(x0, mb.Bottom - 12, mb.Width, 12), leftTop);
            g.DrawString(PrintService.PageLabel(pageNo, totalPages), footFont, metaBrush,
                new RectangleF(x0, mb.Bottom - 12, mb.Width, 12), rightTop);

            e.HasMorePages = rowIdx < rows.Count;
        };

        doc.Print();
        return true;
    }

    /// <summary>Total pages, matching the PrintPage pagination (page 1 loses height to the title/stamp).</summary>
    private static int CountPages(int rowCount, float mbTop, float mbBottom, bool hasStamp)
    {
        if (rowCount == 0) return 1;
        int r = 0, pages = 0;
        float bottom = mbBottom - FooterH;
        while (r < rowCount)
        {
            pages++;
            float y = mbTop;
            if (pages == 1) { y += 20; if (hasStamp) y += 15; y += 4; }
            y += HeaderH;
            int before = r;
            while (r < rowCount && y + RowH <= bottom) { y += RowH; r++; }
            if (r == before) break;
        }
        return Math.Max(pages, 1);
    }

    /// <summary>Shows the print dialog and prints a pre-rendered image (the topology map PNG) scaled to fit the
    /// page, centred. Returns false if the user cancelled.</summary>
    public static bool PrintImage(IntPtr owner, byte[] png)
    {
        using var ms = new MemoryStream(png);
        using var img = Image.FromStream(ms);
        using var doc = new PrintDocument();
        doc.DefaultPageSettings.Margins = new Margins(40, 40, 40, 40);

        doc.PrintPage += (_, e) =>
        {
            var mb = e.MarginBounds;
            double sc = Math.Min((double)mb.Width / img.Width, (double)mb.Height / img.Height);
            if (sc <= 0 || double.IsNaN(sc)) sc = 1;
            int w = (int)(img.Width * sc), h = (int)(img.Height * sc);
            int x = mb.Left + (mb.Width - w) / 2, y = mb.Top + (mb.Height - h) / 2;
            e.Graphics!.DrawImage(img, new Rectangle(x, y, w, h));
            e.HasMorePages = false;
        };

        if (!ShowPrintDialog(owner, doc)) return false;
        doc.DefaultPageSettings.Landscape = true;   // maps always landscape (set on the chosen printer, post-dialog)
        doc.Print();
        return true;
    }

    private static void DrawRow(Graphics g, IReadOnlyList<string> cells, double[] colW, Font font,
        Brush brush, float x0, float y, float h, Pen gridPen, StringFormat fmt)
    {
        float x = x0;
        for (int c = 0; c < colW.Length; c++)
        {
            float w = (float)colW[c];
            string s = c < cells.Count ? OneLine(cells[c]) : "";
            g.DrawString(s, font, brush, new RectangleF(x + Pad, y, w - 2 * Pad, h), fmt);
            x += w;
        }
        g.DrawLine(gridPen, x0, y + h, x0 + (float)colW.Sum(), y + h);
    }

    private static string OneLine(string? s) => (s ?? "").Replace('\r', ' ').Replace('\n', ' ');

    // ---- native print dialog (comdlg32 PrintDlg) --------------------------------------------------------

    private const uint PD_NOSELECTION = 0x00000004;
    private const uint PD_NOPAGENUMS = 0x00000008;
    private const uint PD_USEDEVMODECOPIESANDCOLLATE = 0x00040000;
    private const uint PD_HIDEPRINTTOFILE = 0x00100000;

    /// <summary>Pops the native printer/orientation/copies dialog and applies the user's choice to
    /// <paramref name="doc"/>. Returns false on cancel.</summary>
    private static bool ShowPrintDialog(IntPtr owner, PrintDocument doc)
    {
        var pd = new PRINTDLG
        {
            lStructSize = (uint)Marshal.SizeOf<PRINTDLG>(),
            hwndOwner = owner,
            Flags = PD_NOSELECTION | PD_NOPAGENUMS | PD_USEDEVMODECOPIESANDCOLLATE | PD_HIDEPRINTTOFILE,
            nCopies = 1,
            // ⚠️ hDevMode/hDevNames stay Zero on purpose so PrintDlg builds a CLEAN DEVMODE for whatever printer
            // the user picks. Seeding hDevMode with GetHdevmode() from THIS document — whose PrinterSettings is
            // the system DEFAULT printer (often "Microsoft Print to PDF") — made PrintDlg merge that devmode onto
            // the actually-selected printer. The result spooled but was malformed for the driver, so the job hung
            // at "Unknown status" and never rendered (Brother MFC-L9550CDW: everything else printed, only TikMan
            // didn't). Letting the dialog allocate the devmode itself fixes it.
        };

        try
        {
            if (!PrintDlgW(ref pd)) return false;   // cancelled (CommDlgExtendedError()==0) or dialog error

            // Apply the CHOSEN printer (hDevNames) and its settings (hDevMode) to the document.
            try
            {
                if (pd.hDevNames != IntPtr.Zero) doc.PrinterSettings.SetHdevnames(pd.hDevNames); // chosen printer
                if (pd.hDevMode != IntPtr.Zero)
                {
                    doc.PrinterSettings.SetHdevmode(pd.hDevMode);     // copies / collate / default settings
                    doc.DefaultPageSettings.SetHdevmode(pd.hDevMode); // orientation / paper / margins
                }
            }
            catch { /* keep defaults */ }
            return true;
        }
        finally
        {
            if (pd.hDevMode != IntPtr.Zero) GlobalFree(pd.hDevMode);
            if (pd.hDevNames != IntPtr.Zero) GlobalFree(pd.hDevNames);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PRINTDLG
    {
        public uint lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hDevMode;
        public IntPtr hDevNames;
        public IntPtr hDC;
        public uint Flags;
        public ushort nFromPage;
        public ushort nToPage;
        public ushort nMinPage;
        public ushort nMaxPage;
        public ushort nCopies;
        public IntPtr hInstance;
        public IntPtr lCustData;
        public IntPtr lpfnPrintHook;
        public IntPtr lpfnSetupHook;
        public IntPtr lpPrintTemplateName;
        public IntPtr lpSetupTemplateName;
        public IntPtr hPrintTemplate;
        public IntPtr hSetupTemplate;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PrintDlgW(ref PRINTDLG lppd);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
