#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VideoCutter.Services;
using WpfLine = System.Windows.Shapes.Line;
using WpfPath = System.Windows.Shapes.Path;

namespace VideoCutter.Helpers
{
    public static class WaveformRulerRenderer
    {
        private static readonly Brush MajorTickBrush = CreateFrozenBrush(196, 196, 206);
        private static readonly Brush MinorTickBrush = CreateFrozenBrush(220, 220, 228);
        private static readonly Brush RulerTextBrush = CreateFrozenBrush(120, 120, 130);
        private static readonly Brush KeyframeTickBrush = CreateFrozenBrush(115, 22, 163, 74);
        private static readonly FontFamily MonoFont = new FontFamily("Cascadia Mono, Consolas");

        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        public static void RenderTimeRuler(Canvas rulerCanvas, double width, double duration, double viewStart, double viewDuration)
        {
            rulerCanvas.Children.Clear();
            if (width <= 60 || duration <= 0 || viewDuration <= 0) return;

            double vEnd = viewStart + viewDuration;
            double[] niceSteps = { 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 };
            double targetTicks = Math.Max(4, width / 105.0);
            double rawStep = viewDuration / targetTicks;
            double majorStep = niceSteps.FirstOrDefault(s => s >= rawStep);
            if (majorStep <= 0) majorStep = 3600;
            bool showDec = majorStep < 1.0;

            double firstTick = Math.Floor(viewStart / majorStep) * majorStep;

            for (double t = firstTick; t <= vEnd + majorStep * 0.5; t += majorStep)
            {
                if (t >= viewStart - 0.001 && t <= vEnd + 0.001 && t <= duration + 0.001)
                {
                    double x = ((t - viewStart) / viewDuration) * width;
                    if (x >= 0 && x <= width)
                    {
                        rulerCanvas.Children.Add(new WpfLine
                        {
                            X1 = x, X2 = x, Y1 = 11, Y2 = 18,
                            Stroke = MajorTickBrush, StrokeThickness = 1
                        });

                        if (x < width - 34)
                        {
                            var lbl = new TextBlock
                            {
                                Text = MediaEngineService.FormatRulerLabel(t, showDec),
                                FontFamily = MonoFont,
                                FontSize = 9.5,
                                Foreground = RulerTextBrush
                            };
                            Canvas.SetLeft(lbl, x + 3);
                            Canvas.SetTop(lbl, 1);
                            rulerCanvas.Children.Add(lbl);
                        }
                    }
                }

                double midT = t + majorStep * 0.5;
                if (midT > viewStart && midT < vEnd && midT < duration)
                {
                    double mx = ((midT - viewStart) / viewDuration) * width;
                    rulerCanvas.Children.Add(new WpfLine
                    {
                        X1 = mx, X2 = mx, Y1 = 14, Y2 = 18,
                        Stroke = MinorTickBrush, StrokeThickness = 1
                    });
                }
            }
        }

        public static void RenderWaveform(
            WpfPath targetPath,
            IReadOnlyList<float> peaks,
            int peaksPerSec,
            double width,
            double height,
            double startSec,
            double endSec,
            double stepPx,
            double barWidthPx)
        {
            if (peaks == null || peaks.Count == 0 || width <= 10 || height <= 10 || endSec <= startSec)
            {
                targetPath.Data = null;
                return;
            }

            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                int barCount = Math.Max(24, (int)(width / stepPx));
                double spanSec = endSec - startSec;
                double centerY = height / 2.0;
                double maxHalfH = height * 0.42;

                for (int i = 0; i < barCount; i++)
                {
                    double t0 = startSec + (i / (double)barCount) * spanSec;
                    double t1 = startSec + ((i + 1) / (double)barCount) * spanSec;

                    int idx0 = Math.Clamp((int)(t0 * peaksPerSec), 0, peaks.Count - 1);
                    int idx1 = Math.Clamp((int)(t1 * peaksPerSec), idx0, peaks.Count - 1);

                    float peak = 0f;
                    for (int k = idx0; k <= idx1; k++)
                        if (peaks[k] > peak) peak = peaks[k];

                    double amp = Math.Pow(peak, 0.72);
                    double halfH = Math.Max(1.2, amp * maxHalfH);
                    double x = i * stepPx;
                    double yTop = centerY - halfH;
                    double yBot = centerY + halfH;

                    ctx.BeginFigure(new Point(x, yTop), true, true);
                    ctx.LineTo(new Point(x + barWidthPx, yTop), false, false);
                    ctx.LineTo(new Point(x + barWidthPx, yBot), false, false);
                    ctx.LineTo(new Point(x, yBot), false, false);
                }
            }
            geom.Freeze();
            targetPath.Data = geom;
        }

        public static void RenderKeyframeTicks(
            Canvas ticksCanvas,
            IReadOnlyList<double> keyframes,
            double width,
            double height,
            double duration,
            double viewStart,
            double viewDuration)
        {
            ticksCanvas.Children.Clear();
            if (width <= 0 || duration <= 0 || keyframes == null || keyframes.Count == 0 || viewDuration <= 0)
                return;

            double vEnd = viewStart + viewDuration;
            var visible = keyframes.Where(k => k >= viewStart && k <= vEnd).ToList();
            int step = Math.Max(1, visible.Count / 220);

            for (int i = 0; i < visible.Count; i += step)
            {
                double x = ((visible[i] - viewStart) / viewDuration) * width;
                ticksCanvas.Children.Add(new WpfLine
                {
                    X1 = x, X2 = x, Y1 = height - 11, Y2 = height,
                    Stroke = KeyframeTickBrush, StrokeThickness = 1
                });
            }
        }
    }
}