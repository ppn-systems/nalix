// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Nalix.Harness.Desktop.Controls;

/// <summary>
/// Synchronized stacked multi-lane telemetry control modeled after <c>n12d</c> <c>UiLanes</c>.
/// Renders Throughput (RPS), Tail Latency (dual p95 + p50 overlay), and Wire Traffic (Mbps)
/// on one shared time axis with synchronized pointer scrubbing.
/// </summary>
internal sealed class MetricLanesControl : Control
{
    private const double LeftHeadWidth = 224.0;
    private const double RightScaleWidth = 76.0;
    private const double LaneHeight = 84.0;
    private const double AxisHeight = 28.0;

    private static readonly SolidColorBrush s_defaultChart1 = new(Color.Parse("#3987E5"));
    private static readonly SolidColorBrush s_defaultChart2 = new(Color.Parse("#D95926"));
    private static readonly SolidColorBrush s_defaultChart3 = new(Color.Parse("#199E70"));
    private static readonly SolidColorBrush s_defaultHairline = new(Color.Parse("#262B2E"));
    private static readonly SolidColorBrush s_defaultAxisBorder = new(Color.Parse("#3C4448"));
    private static readonly SolidColorBrush s_defaultTextPrimary = new(Color.Parse("#ECEFF0"));
    private static readonly SolidColorBrush s_defaultTextSecondary = new(Color.Parse("#A7B1B6"));
    private static readonly SolidColorBrush s_defaultTextMuted = new(Color.Parse("#8B969B"));
    private static readonly SolidColorBrush s_defaultEmptyWell = new(Color.Parse("#23282B"));

    private int _hoverIndex = -1;

    public static readonly StyledProperty<IReadOnlyList<double>?> RpsValuesProperty =
        AvaloniaProperty.Register<MetricLanesControl, IReadOnlyList<double>?>(nameof(RpsValues));

    public static readonly StyledProperty<IReadOnlyList<double>?> P95ValuesProperty =
        AvaloniaProperty.Register<MetricLanesControl, IReadOnlyList<double>?>(nameof(P95Values));

    public static readonly StyledProperty<IReadOnlyList<double>?> P50ValuesProperty =
        AvaloniaProperty.Register<MetricLanesControl, IReadOnlyList<double>?>(nameof(P50Values));

    public static readonly StyledProperty<IReadOnlyList<double>?> MbpsValuesProperty =
        AvaloniaProperty.Register<MetricLanesControl, IReadOnlyList<double>?>(nameof(MbpsValues));

    public static readonly StyledProperty<string> LiveRpsTextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(LiveRpsText), "0");

    public static readonly StyledProperty<string> AvgRpsTextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(AvgRpsText), "0");

    public static readonly StyledProperty<string> P95TextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(P95Text), "0.0 µs");

    public static readonly StyledProperty<string> P50TextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(P50Text), "0.0 µs");

    public static readonly StyledProperty<string> P99TextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(P99Text), "0.0 µs");

    public static readonly StyledProperty<string> MbpsTextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(MbpsText), "0.00 Mbps");

    public static readonly StyledProperty<string> TotalOpsTextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(TotalOpsText), "0");

    public static readonly StyledProperty<string> ErrorsTextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(ErrorsText), "0");

    public static readonly StyledProperty<string> WindowStartTextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(WindowStartText), "--:--:--");

    public static readonly StyledProperty<string> WindowEndTextProperty =
        AvaloniaProperty.Register<MetricLanesControl, string>(nameof(WindowEndText), "--:--:--");

    public static readonly StyledProperty<IBrush?> Chart1BrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(Chart1Brush), s_defaultChart1);

    public static readonly StyledProperty<IBrush?> Chart2BrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(Chart2Brush), s_defaultChart2);

    public static readonly StyledProperty<IBrush?> Chart3BrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(Chart3Brush), s_defaultChart3);

    public static readonly StyledProperty<IBrush?> HairlineBrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(HairlineBrush), s_defaultHairline);

    public static readonly StyledProperty<IBrush?> AxisBorderBrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(AxisBorderBrush), s_defaultAxisBorder);

    public static readonly StyledProperty<IBrush?> TextPrimaryBrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(TextPrimaryBrush), s_defaultTextPrimary);

    public static readonly StyledProperty<IBrush?> TextSecondaryBrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(TextSecondaryBrush), s_defaultTextSecondary);

    public static readonly StyledProperty<IBrush?> TextMutedBrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(TextMutedBrush), s_defaultTextMuted);

    public static readonly StyledProperty<IBrush?> EmptyWellBrushProperty =
        AvaloniaProperty.Register<MetricLanesControl, IBrush?>(nameof(EmptyWellBrush), s_defaultEmptyWell);

    static MetricLanesControl() => AffectsRender<MetricLanesControl>(
        RpsValuesProperty,
        P95ValuesProperty,
        P50ValuesProperty,
        MbpsValuesProperty,
        LiveRpsTextProperty,
        AvgRpsTextProperty,
        P95TextProperty,
        P50TextProperty,
        P99TextProperty,
        MbpsTextProperty,
        TotalOpsTextProperty,
        ErrorsTextProperty,
        WindowStartTextProperty,
        WindowEndTextProperty,
        Chart1BrushProperty,
        Chart2BrushProperty,
        Chart3BrushProperty,
        HairlineBrushProperty,
        AxisBorderBrushProperty,
        TextPrimaryBrushProperty,
        TextSecondaryBrushProperty,
        TextMutedBrushProperty,
        EmptyWellBrushProperty);

    public IReadOnlyList<double>? RpsValues
    {
        get => this.GetValue(RpsValuesProperty);
        set => this.SetValue(RpsValuesProperty, value);
    }

    public IReadOnlyList<double>? P95Values
    {
        get => this.GetValue(P95ValuesProperty);
        set => this.SetValue(P95ValuesProperty, value);
    }

    public IReadOnlyList<double>? P50Values
    {
        get => this.GetValue(P50ValuesProperty);
        set => this.SetValue(P50ValuesProperty, value);
    }

    public IReadOnlyList<double>? MbpsValues
    {
        get => this.GetValue(MbpsValuesProperty);
        set => this.SetValue(MbpsValuesProperty, value);
    }

    public string LiveRpsText
    {
        get => this.GetValue(LiveRpsTextProperty);
        set => this.SetValue(LiveRpsTextProperty, value);
    }

    public string AvgRpsText
    {
        get => this.GetValue(AvgRpsTextProperty);
        set => this.SetValue(AvgRpsTextProperty, value);
    }

    public string P95Text
    {
        get => this.GetValue(P95TextProperty);
        set => this.SetValue(P95TextProperty, value);
    }

    public string P50Text
    {
        get => this.GetValue(P50TextProperty);
        set => this.SetValue(P50TextProperty, value);
    }

    public string P99Text
    {
        get => this.GetValue(P99TextProperty);
        set => this.SetValue(P99TextProperty, value);
    }

    public string MbpsText
    {
        get => this.GetValue(MbpsTextProperty);
        set => this.SetValue(MbpsTextProperty, value);
    }

    public string TotalOpsText
    {
        get => this.GetValue(TotalOpsTextProperty);
        set => this.SetValue(TotalOpsTextProperty, value);
    }

    public string ErrorsText
    {
        get => this.GetValue(ErrorsTextProperty);
        set => this.SetValue(ErrorsTextProperty, value);
    }

    public string WindowStartText
    {
        get => this.GetValue(WindowStartTextProperty);
        set => this.SetValue(WindowStartTextProperty, value);
    }

    public string WindowEndText
    {
        get => this.GetValue(WindowEndTextProperty);
        set => this.SetValue(WindowEndTextProperty, value);
    }

    public IBrush? Chart1Brush
    {
        get => this.GetValue(Chart1BrushProperty);
        set => this.SetValue(Chart1BrushProperty, value);
    }

    public IBrush? Chart2Brush
    {
        get => this.GetValue(Chart2BrushProperty);
        set => this.SetValue(Chart2BrushProperty, value);
    }

    public IBrush? Chart3Brush
    {
        get => this.GetValue(Chart3BrushProperty);
        set => this.SetValue(Chart3BrushProperty, value);
    }

    public IBrush? HairlineBrush
    {
        get => this.GetValue(HairlineBrushProperty);
        set => this.SetValue(HairlineBrushProperty, value);
    }

    public IBrush? AxisBorderBrush
    {
        get => this.GetValue(AxisBorderBrushProperty);
        set => this.SetValue(AxisBorderBrushProperty, value);
    }

    public IBrush? TextPrimaryBrush
    {
        get => this.GetValue(TextPrimaryBrushProperty);
        set => this.SetValue(TextPrimaryBrushProperty, value);
    }

    public IBrush? TextSecondaryBrush
    {
        get => this.GetValue(TextSecondaryBrushProperty);
        set => this.SetValue(TextSecondaryBrushProperty, value);
    }

    public IBrush? TextMutedBrush
    {
        get => this.GetValue(TextMutedBrushProperty);
        set => this.SetValue(TextMutedBrushProperty, value);
    }

    public IBrush? EmptyWellBrush
    {
        get => this.GetValue(EmptyWellBrushProperty);
        set => this.SetValue(EmptyWellBrushProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 900.0 : availableSize.Width;
        return new Size(width, (LaneHeight * 3.0) + AxisHeight);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double totalW = this.Bounds.Width;
        if (totalW < LeftHeadWidth + RightScaleWidth + 40.0)
        {
            return;
        }

        double plotX = LeftHeadWidth;
        double plotW = totalW - LeftHeadWidth - RightScaleWidth;

        IBrush chart1 = this.Chart1Brush ?? s_defaultChart1;
        IBrush chart2 = this.Chart2Brush ?? s_defaultChart2;
        IBrush chart3 = this.Chart3Brush ?? s_defaultChart3;
        IBrush hairline = this.HairlineBrush ?? s_defaultHairline;
        IBrush axisBorder = this.AxisBorderBrush ?? s_defaultAxisBorder;
        IBrush textPrimary = this.TextPrimaryBrush ?? s_defaultTextPrimary;
        IBrush textSecondary = this.TextSecondaryBrush ?? s_defaultTextSecondary;
        IBrush textMuted = this.TextMutedBrush ?? s_defaultTextMuted;
        IBrush emptyWell = this.EmptyWellBrush ?? s_defaultEmptyWell;

        IReadOnlyList<double>? rps = this.RpsValues;
        IReadOnlyList<double>? p95 = this.P95Values;
        IReadOnlyList<double>? p50 = this.P50Values;
        IReadOnlyList<double>? mbps = this.MbpsValues;

        bool hasSamples = rps is { Count: >= 2 };
        int sampleCount = rps?.Count ?? 0;
        int activeHover = hasSamples && _hoverIndex >= 0 && _hoverIndex < sampleCount ? _hoverIndex : -1;

        // Lane 1: Throughput (RPS)
        string rpsValue = activeHover >= 0 && rps is not null
            ? $"{FormatCompact(rps[activeHover])} /s"
            : $"{this.LiveRpsText} /s";
        string rpsFact = $"avg {this.AvgRpsText} /s";
        double rpsMax = ComputeCeiling(rps, null, 100.0);
        this.RenderLane(
            context,
            laneIndex: 0,
            plotX,
            plotW,
            label: "Throughput",
            primaryValue: rpsValue,
            subFactPrefix: null,
            subFactSwatch: null,
            subFactText: rpsFact,
            scaleText: $"{FormatCompact(rpsMax)} /s",
            dotBrush: chart1,
            primarySeries: rps,
            primaryBrush: chart1,
            secondarySeries: null,
            secondaryBrush: null,
            ceiling: rpsMax,
            hoverIndex: activeHover,
            hairline,
            textPrimary,
            textSecondary,
            textMuted,
            emptyWell);

        // Lane 2: Tail Latency (p95 + p50 dual-series overlay)
        string p95Value = activeHover >= 0 && p95 is not null && activeHover < p95.Count
            ? $"{p95[activeHover]:F1} µs"
            : this.P95Text;
        string p50Sub = activeHover >= 0 && p50 is not null && activeHover < p50.Count
            ? $"p50 {p50[activeHover]:F1} µs · p99 {this.P99Text}"
            : $"p50 {this.P50Text} · p99 {this.P99Text}";
        double latMax = ComputeCeiling(p95, p50, 10.0);
        this.RenderLane(
            context,
            laneIndex: 1,
            plotX,
            plotW,
            label: "Tail latency p95",
            primaryValue: p95Value,
            subFactPrefix: null,
            subFactSwatch: chart1,
            subFactText: p50Sub,
            scaleText: $"{FormatCompact(latMax)} µs",
            dotBrush: chart2,
            primarySeries: p95,
            primaryBrush: chart2,
            secondarySeries: p50,
            secondaryBrush: chart1,
            ceiling: latMax,
            hoverIndex: activeHover,
            hairline,
            textPrimary,
            textSecondary,
            textMuted,
            emptyWell);

        // Lane 3: Wire Traffic (Mbps)
        string mbpsValue = activeHover >= 0 && mbps is not null && activeHover < mbps.Count
            ? $"{mbps[activeHover]:F2} Mbps"
            : this.MbpsText;
        string opsFact = $"{this.TotalOpsText} ops · {this.ErrorsText} errors";
        double mbpsMax = ComputeCeiling(mbps, null, 1.0);
        this.RenderLane(
            context,
            laneIndex: 2,
            plotX,
            plotW,
            label: "Wire traffic",
            primaryValue: mbpsValue,
            subFactPrefix: null,
            subFactSwatch: null,
            subFactText: opsFact,
            scaleText: $"{FormatCompact(mbpsMax)} Mbps",
            dotBrush: chart3,
            primarySeries: mbps,
            primaryBrush: chart3,
            secondarySeries: null,
            secondaryBrush: null,
            ceiling: mbpsMax,
            hoverIndex: activeHover,
            hairline,
            textPrimary,
            textSecondary,
            textMuted,
            emptyWell);

        // Shared synchronized crosshair guide spanning all 3 lanes
        if (activeHover >= 0 && sampleCount >= 2)
        {
            double guideX = plotX + (plotW * activeHover / (sampleCount - 1));
            Pen guidePen = new(textPrimary, 1.0);
            using (context.PushOpacity(0.65))
            {
                context.DrawLine(guidePen, new Point(guideX, 0.0), new Point(guideX, LaneHeight * 3.0));
            }
        }

        // Bottom shared time-axis bar
        double axisY = LaneHeight * 3.0;
        context.DrawLine(new Pen(axisBorder, 1.0), new Point(0.0, axisY), new Point(totalW, axisY));

        Typeface monoFace = new("Cascadia Mono, Cascadia Code, Consolas, monospace");
        Typeface monoBoldFace = new("Cascadia Mono, Cascadia Code, Consolas, monospace", FontStyle.Normal, FontWeight.SemiBold);

        FormattedText startLabel = new(
            this.WindowStartText,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            monoFace,
            11.5,
            textMuted);
        context.DrawText(startLabel, new Point(plotX, axisY + 7.0));

        FormattedText endLabel = new(
            this.WindowEndText,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            monoBoldFace,
            11.5,
            textPrimary);
        context.DrawText(endLabel, new Point(Math.Max(plotX, plotX + plotW - endLabel.Width), axisY + 7.0));
    }

    private void RenderLane(
        DrawingContext context,
        int laneIndex,
        double plotX,
        double plotW,
        string label,
        string primaryValue,
        string? subFactPrefix,
        IBrush? subFactSwatch,
        string subFactText,
        string scaleText,
        IBrush dotBrush,
        IReadOnlyList<double>? primarySeries,
        IBrush primaryBrush,
        IReadOnlyList<double>? secondarySeries,
        IBrush? secondaryBrush,
        double ceiling,
        int hoverIndex,
        IBrush hairline,
        IBrush textPrimary,
        IBrush textSecondary,
        IBrush textMuted,
        IBrush emptyWell)
    {
        double laneTop = laneIndex * LaneHeight;
        if (laneIndex > 0)
        {
            context.DrawLine(new Pen(hairline, 1.0), new Point(0.0, laneTop), new Point(this.Bounds.Width, laneTop));
        }

        Typeface sansFace = new("Inter");
        Typeface monoBoldFace = new("Cascadia Mono, Cascadia Code, Consolas, monospace", FontStyle.Normal, FontWeight.SemiBold);
        Typeface monoFace = new("Cascadia Mono, Cascadia Code, Consolas, monospace");

        double headRight = LeftHeadWidth - 20.0;

        // Status dot + Label on left
        context.DrawEllipse(dotBrush, null, new Point(4.0, laneTop + 31.0), 3.5, 3.5);
        FormattedText labelFt = new(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            sansFace,
            13.0,
            textSecondary);
        context.DrawText(labelFt, new Point(14.0, laneTop + 22.0));

        // Right-aligned primary numeric value in head column
        FormattedText valueFt = new(
            primaryValue,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            monoBoldFace,
            17.5,
            textPrimary);
        context.DrawText(valueFt, new Point(Math.Max(14.0, headRight - valueFt.Width), laneTop + 19.0));

        // Right-aligned secondary fact line under value
        FormattedText factFt = new(
            string.IsNullOrEmpty(subFactPrefix) ? subFactText : $"{subFactPrefix} {subFactText}",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            monoFace,
            11.5,
            textMuted);
        double factX = Math.Max(14.0, headRight - factFt.Width);
        if (subFactSwatch is not null)
        {
            context.FillRectangle(subFactSwatch, new Rect(Math.Max(14.0, factX - 16.0), laneTop + 51.0, 11.0, 3.0), 1.5f);
        }

        context.DrawText(factFt, new Point(factX, laneTop + 45.0));

        // Right-side scale ceiling
        FormattedText scaleFt = new(
            scaleText,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            monoFace,
            11.5,
            textMuted);
        context.DrawText(scaleFt, new Point(plotX + plotW + 12.0, laneTop + 10.0));

        // Plot region
        double plotTop = laneTop + 12.0;
        double plotH = LaneHeight - 20.0;

        if (primarySeries is null || primarySeries.Count < 2)
        {
            context.DrawLine(new Pen(emptyWell, 2.0), new Point(plotX, plotTop + plotH), new Point(plotX + plotW, plotTop + plotH));
            return;
        }

        if (secondarySeries is { Count: >= 2 } && secondaryBrush is not null)
        {
            this.DrawSeries(context, secondarySeries, secondaryBrush, plotX, plotTop, plotW, plotH, ceiling, strokeWidth: 1.5, fillArea: false, hoverIndex, textPrimary);
        }

        this.DrawSeries(context, primarySeries, primaryBrush, plotX, plotTop, plotW, plotH, ceiling, strokeWidth: 1.9, fillArea: true, hoverIndex, textPrimary);
    }

    private void DrawSeries(
        DrawingContext context,
        IReadOnlyList<double> values,
        IBrush brush,
        double plotX,
        double plotTop,
        double plotW,
        double plotH,
        double ceiling,
        double strokeWidth,
        bool fillArea,
        int hoverIndex,
        IBrush textPrimary)
    {
        Color color = brush is ISolidColorBrush solid ? solid.Color : s_defaultChart1.Color;

        StreamGeometry lineGeo = new();
        StreamGeometry fillGeo = new();
        Point hoverPt = default;
        bool hasHover = false;

        using (StreamGeometryContext lineCtx = lineGeo.Open())
        using (StreamGeometryContext fillCtx = fillGeo.Open())
        {
            for (int i = 0; i < values.Count; i++)
            {
                double x = plotX + (plotW * i / (values.Count - 1));
                double norm = Math.Clamp(values[i] / ceiling, 0.0, 1.0);
                double y = plotTop + plotH - (norm * plotH);
                Point pt = new(x, y);

                if (i == hoverIndex)
                {
                    hoverPt = pt;
                    hasHover = true;
                }

                if (i == 0)
                {
                    lineCtx.BeginFigure(pt, isFilled: false);
                    if (fillArea)
                    {
                        fillCtx.BeginFigure(new Point(x, plotTop + plotH), isFilled: true);
                        fillCtx.LineTo(pt);
                    }
                }
                else
                {
                    lineCtx.LineTo(pt);
                    if (fillArea)
                    {
                        fillCtx.LineTo(pt);
                    }
                }
            }

            lineCtx.EndFigure(isClosed: false);
            if (fillArea)
            {
                fillCtx.LineTo(new Point(plotX + plotW, plotTop + plotH));
                fillCtx.EndFigure(isClosed: true);
            }
        }

        if (fillArea)
        {
            LinearGradientBrush areaBrush = new()
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(36, color.R, color.G, color.B), 0),
                    new GradientStop(Color.FromArgb(3, color.R, color.G, color.B), 1)
                ]
            };
            context.DrawGeometry(areaBrush, null, fillGeo);
        }

        Pen linePen = new(brush, strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, linePen, lineGeo);

        if (hasHover)
        {
            context.DrawEllipse(textPrimary, null, hoverPt, 4.5, 4.5);
            context.DrawEllipse(brush, null, hoverPt, 2.8, 2.8);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        IReadOnlyList<double>? values = this.RpsValues;
        if (values is null || values.Count < 2)
        {
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                this.InvalidateVisual();
            }

            return;
        }

        double plotW = Math.Max(1.0, this.Bounds.Width - LeftHeadWidth - RightScaleWidth);
        Point pos = e.GetPosition(this);
        if (pos.X < LeftHeadWidth || pos.X > LeftHeadWidth + plotW || pos.Y > LaneHeight * 3.0)
        {
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                this.InvalidateVisual();
            }

            return;
        }

        double ratio = Math.Clamp((pos.X - LeftHeadWidth) / plotW, 0.0, 1.0);
        int idx = (int)Math.Round(ratio * (values.Count - 1));
        if (idx != _hoverIndex)
        {
            _hoverIndex = idx;
            this.InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            this.InvalidateVisual();
        }
    }

    private static double ComputeCeiling(IReadOnlyList<double>? primary, IReadOnlyList<double>? secondary, double minFloor)
    {
        double max = minFloor;
        if (primary is not null)
        {
            for (int i = 0; i < primary.Count; i++)
            {
                if (primary[i] > max)
                {
                    max = primary[i];
                }
            }
        }

        if (secondary is not null)
        {
            for (int i = 0; i < secondary.Count; i++)
            {
                if (secondary[i] > max)
                {
                    max = secondary[i];
                }
            }
        }

        return max * 1.12;
    }

    private static string FormatCompact(double value)
    {
        if (value >= 1_000_000.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F2}M", value / 1_000_000.0);
        }

        if (value >= 1_000.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F1}k", value / 1_000.0);
        }

        if (value >= 100.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F0}", value);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:F1}", value);
    }
}
