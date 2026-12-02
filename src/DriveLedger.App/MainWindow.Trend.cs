using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using DriveLedger.Core;

namespace DriveLedger.App;

public partial class MainWindow
{
    const string TrendInstructions = "悬停查看占用增减，点击锁定下方来源。采样缺口处留空。";
    static readonly Brush Increase = Brushes.Firebrick;
    static readonly Brush Release = Brushes.SeaGreen;
    static readonly Brush SelectedBand = Brushes.AliceBlue;
    IReadOnlyList<DiskCandle> candles = [];
    DiskCandle? displayedSource;

    void DrawTrend()
    {
        Trend.Children.Clear();
        TrendHint.Text = TrendInstructions;
        if (report is not { FirstObservation: { } first, LastObservation: { } last } ||
            candles.Count == 0 || first.At >= last.At)
        {
            TrendLabel.Text = "整盘已用空间 · 连续样本不足";
            return;
        }

        var interval = DiskTrend.IntervalFor(report.To - report.From);
        var intervalLabel = interval.TotalDays >= 1 ? $"{interval.TotalDays:0} 天"
            : interval.TotalHours >= 1 ? $"{interval.TotalHours:0.#} 小时" : $"{interval.TotalMinutes:0} 分钟";
        TrendLabel.Text = $"整盘已用空间 · {intervalLabel}蜡烛";
        const double left = 82, top = 10, right = 11, bottom = 26;
        var width = Trend.ActualWidth - left - right;
        var height = Trend.ActualHeight - top - bottom;
        if (width < 30 || height < 20) return;

        var high = candles.Max(item => item.High);
        var low = candles.Min(item => item.Low);
        double X(DateTimeOffset time) => left + (time - first.At).TotalSeconds / (last.At - first.At).TotalSeconds * width;
        double Y(long bytes) => high == low ? top + height / 2 : top + (double)(high - bytes) / (high - low) * height;
        for (var i = 0; i <= 2; i++)
        {
            var y = top + height * i / 2;
            AddLine(left, y, left + width, y, Brushes.Gainsboro);
            AddLabel(Bytes(high - (long)((high - low) * (i / 2.0))), 0, y - 7);
        }
        for (var i = 0; i <= 3; i++)
        {
            var time = first.At + (last.At - first.At) * (i / 3.0);
            var label = time.ToLocalTime().ToString(report.To - report.From <= TimeSpan.FromDays(1) ? "HH:mm" : "MM-dd HH:mm");
            AddLabel(label, Math.Clamp(X(time) - 22, left - 6, Math.Max(left - 6, Trend.ActualWidth - 62)), top + height + 7);
        }

        foreach (var candle in candles)
        {
            var startX = X(candle.Start);
            var endX = X(candle.End);
            var span = Math.Max(0.5, endX - startX);
            var x = (startX + endX) / 2;
            var color = candle.Close > candle.Open ? Increase : candle.Close < candle.Open ? Release : Brushes.SlateGray;
            if (displayedSource?.Start == candle.Start)
                AddRectangle(startX, top, span, height, SelectedBand);
            AddLine(x, Y(candle.High), x, Y(candle.Low), color);
            var bodyWidth = Math.Clamp(span * 0.78, 1, 21);
            var bodyTop = Math.Min(Y(candle.Open), Y(candle.Close));
            var bodyHeight = Math.Max(2, Math.Abs(Y(candle.Open) - Y(candle.Close)));
            AddRectangle(x - bodyWidth / 2, bodyTop, bodyWidth, bodyHeight, color);

            var hit = AddRectangle(startX, top, span, height, Brushes.Transparent);
            hit.IsHitTestVisible = true;
            hit.Cursor = Cursors.Hand;
            hit.Tag = candle;
            var net = candle.Close - candle.Open;
            var movement = $"增加 {Bytes(candle.AddedBytes)}　释放 {Bytes(candle.ReleasedBytes)}　净变化 {Bytes(net)}";
            hit.ToolTip = $"{Time(candle.Start)} → {Time(candle.End)}\n{movement}\n" +
                $"开 {Bytes(candle.Open)}　高 {Bytes(candle.High)}　低 {Bytes(candle.Low)}　收 {Bytes(candle.Close)}";
            ToolTipService.SetInitialShowDelay(hit, 180);
            hit.MouseEnter += (_, _) => TrendHint.Text =
                $"{candle.Start.ToLocalTime():MM-dd HH:mm} – {candle.End.ToLocalTime():MM-dd HH:mm}   {movement}";
            hit.MouseLeave += TrendMouseLeave;
            hit.MouseLeftButtonUp += CandleClicked;
        }
    }

    async void CandleClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DiskCandle candle }) return;
        selectedCandle = candle;
        e.Handled = true;
        await RefreshAsync(sourcesOnly: true);
    }

    void TrendMouseLeave(object sender, MouseEventArgs e) => TrendHint.Text = TrendInstructions;

    Rectangle AddRectangle(double x, double y, double width, double height, Brush brush)
    {
        var shape = new Rectangle { Width = width, Height = height, Fill = brush, IsHitTestVisible = false };
        Canvas.SetLeft(shape, x);
        Canvas.SetTop(shape, y);
        Trend.Children.Add(shape);
        return shape;
    }

    void AddLine(double x1, double y1, double x2, double y2, Brush brush) =>
        Trend.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = 1, IsHitTestVisible = false });

    void AddLabel(string text, double x, double y)
    {
        var label = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.DimGray, IsHitTestVisible = false };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        Trend.Children.Add(label);
    }
}
