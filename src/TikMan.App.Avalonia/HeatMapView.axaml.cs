using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using TikMan.Core.Fleet;
using TikMan.Core.Health;
using TikMan.Core.Storage;
using static TikMan.Core.Localization.LocalizationManager;

namespace TikMan.App.Avalonia;

/// <summary>The heat-map tab: one row per device, a column per temperature sensor (the device's own CPU/board
/// first, then its SFP modules), each cell coloured blue (cold) → green (normal) → red (hot). Columns are the
/// union across the fleet, so the table has as many SFP columns as the busiest device; a device without a given
/// sensor shows a blank grey cell.
/// <para>The table and the colour scale come from <see cref="TikMan.Core.Health"/> (shared with the web view);
/// this only builds the dynamic grid. ⚠️ The temperatures are currently a scaffold mock (see
/// <see cref="FleetService.ReadTemperaturesAsync"/>) until the real per-vendor read is pinned.</para></summary>
public partial class HeatMapView : UserControl
{
    private FleetService? _fleet;
    private AppData? _appData;
    // ⚠️ FindControl, not x:Name fields (see BackupAllView).
    private DataGrid _grid = null!;
    private TextBlock _emptyNotice = null!;

    // A sensor a device does not have: a faint grey cell, distinct from any temperature colour.
    private static readonly IBrush NoSensor = new SolidColorBrush(Color.FromRgb(0xF0, 0xF1, 0xF2));

    public HeatMapView()
    {
        AvaloniaXamlLoader.Load(this);
        _grid = this.FindControl<DataGrid>("Grid")!;
        _emptyNotice = this.FindControl<TextBlock>("EmptyNotice")!;
    }

    public void Attach(FleetService fleet, AppData appData)
    {
        _fleet = fleet;
        _appData = appData;
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => Reload();

    /// <summary>Reads the temperatures and rebuilds the grid (columns are dynamic, so both columns and rows are
    /// rebuilt each time). Async because the read is a network round trip per device.</summary>
    public async void Reload()
    {
        if (_fleet is null) return;
        var unit = _appData?.TemperatureUnit ?? TempUnit.Celsius;

        TempTableData table;
        try { table = await _fleet.ReadTemperaturesAsync(); }
        catch { return; }

        // Columns: device name, then one per sensor, then an empty filler.
        _grid.Columns.Clear();
        // Name column sized to the longest device name + ~15 % headroom, instead of a big star column that
        // pushed the values off to the right.
        var typeface = new Typeface(FontFamily.Default);
        double maxName = 0;
        foreach (var r in table.Rows)
        {
            var ft = new FormattedText(r.Name ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, 13, Brushes.Black);
            if (ft.Width > maxName) maxName = ft.Width;
        }
        double nameWidth = maxName * 1.15 + 24;   // +15 % on the text, plus the cell's own padding
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = T("Av_ColName"),
            Binding = new Binding("Name"),
            Width = new DataGridLength(nameWidth),
            IsReadOnly = true,
        });
        for (int i = 0; i < table.Columns.Count; i++)
            _grid.Columns.Add(new DataGridTemplateColumn
            {
                Header = table.Columns[i].Label,
                CellTemplate = CellTemplate(i),
                Width = DataGridLength.Auto,   // each sensor column fits its own width; they pack to the left
                IsReadOnly = true,
            });
        // ⚠️ Trailing filler: a star column with no content absorbs the leftover width, so the value columns
        // sit right after the name instead of being spread across to the far right edge.
        _grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "",
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            CellTemplate = new FuncDataTemplate<HeatRowVm>((_, _) => new Panel()),
            IsReadOnly = true,
        });

        // Rows: each cell pre-formatted (unit) and pre-coloured.
        var rows = new List<HeatRowVm>();
        foreach (var r in table.Rows)
        {
            var cells = r.Cells.Select(c => c is null
                ? new HeatCell { Text = "", Background = NoSensor }
                : new HeatCell { Text = TempScale.Format(c.Value, unit), Background = Brush(c.Value) }).ToList();
            rows.Add(new HeatRowVm { Name = r.Name, Cells = cells });
        }
        _grid.ItemsSource = rows;
        _emptyNotice.IsVisible = rows.Count == 0;
    }

    private static IBrush Brush(double celsius)
    {
        var (r, g, b) = TempScale.ColorFor(celsius);
        return new SolidColorBrush(Color.FromRgb(r, g, b));
    }

    /// <summary>The cell template for sensor column <paramref name="index"/>: a coloured plate with the value,
    /// bound to the row's cell at that index (columns are dynamic, so the binding is by position).</summary>
    private static IDataTemplate CellTemplate(int index) => new FuncDataTemplate<HeatRowVm>((_, _) =>
    {
        var text = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.Black,
            Margin = new global::Avalonia.Thickness(6, 3),
        };
        text.Bind(TextBlock.TextProperty, new Binding($"Cells[{index}].Text"));
        var plate = new Border { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Child = text };
        plate.Bind(Border.BackgroundProperty, new Binding($"Cells[{index}].Background"));
        return plate;
    });
}

/// <summary>One device row in the heat map: its name and a cell per sensor column (aligned by position).</summary>
public sealed class HeatRowVm
{
    public string Name { get; init; } = "";
    public IReadOnlyList<HeatCell> Cells { get; init; } = Array.Empty<HeatCell>();
}

/// <summary>One coloured cell: the formatted value and its heat colour (grey when the device lacks the sensor).</summary>
public sealed class HeatCell
{
    public string Text { get; init; } = "";
    public IBrush Background { get; init; } = Brushes.Transparent;
}
