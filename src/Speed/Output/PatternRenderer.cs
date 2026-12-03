using Speed.Core;

namespace Speed.Output;

/// <summary>
/// Draws test patterns straight into a BGRA buffer at the output's native size, so every
/// edge lands on a whole pixel and no scaling or smoothing touches the bars.
/// Values are 8-bit full-range RGB; the DeckLink driver maps 0–255 to video levels (16–235)
/// on SDI and HDMI, so 0 is reference black and 255 is 100% white.
/// </summary>
public static class PatternRenderer
{
    private readonly record struct Rgb(byte R, byte G, byte B);

    private static byte P(double percent) => (byte)Math.Clamp(Math.Round(percent * 2.55), 0, 255);
    private static Rgb Gray(double percent) => new(P(percent), P(percent), P(percent));

    private static Rgb[] Bars(double percent)
    {
        byte v = P(percent);
        return
        [
            new(v, v, v), // white
            new(v, v, 0), // yellow
            new(0, v, v), // cyan
            new(0, v, 0), // green
            new(v, 0, v), // magenta
            new(v, 0, 0), // red
            new(0, 0, v), // blue
        ];
    }

    private static readonly Rgb Black = new(0, 0, 0);
    private static readonly Rgb White = new(255, 255, 255);
    private static readonly Rgb EdgeRed = new(255, 0, 0);

    /// <summary>Line weight that reads the same at every size: 2 px at 1080, 4 px at 2160, 1 px at SD.</summary>
    public static int LineWeight(int height) => Math.Max(1, (int)Math.Round(height / 540.0));

    public static void Render(byte[] px, int w, int h, TestPatternKind kind)
    {
        var c = new Canvas(px, w, h);
        switch (kind)
        {
            case TestPatternKind.SmpteHdBars: SmpteHdBars(c); break;
            case TestPatternKind.Bars75: FullFieldBars(c, 75); break;
            case TestPatternKind.Bars100: FullFieldBars(c, 100); break;
            case TestPatternKind.Grid: Grid(c); break;
            case TestPatternKind.SafeAreas: SafeAreas(c); break;
            case TestPatternKind.GrayRamp: GrayRamp(c); break;
            case TestPatternKind.Black: c.Fill(0, 0, w, h, Black); break;
            case TestPatternKind.White: c.Fill(0, 0, w, h, White); break;
            case TestPatternKind.Gray50: c.Fill(0, 0, w, h, Gray(50)); break;
            case TestPatternKind.Red: c.Fill(0, 0, w, h, new Rgb(255, 0, 0)); break;
            case TestPatternKind.Green: c.Fill(0, 0, w, h, new Rgb(0, 255, 0)); break;
            case TestPatternKind.Blue: c.Fill(0, 0, w, h, new Rgb(0, 0, 255)); break;
        }
    }

    /// <summary>
    /// HD color bars after SMPTE RP 219 / ARIB STD-B28: 75% bars in the 4:3 area with 40% gray
    /// sides, then the 100% cyan / white / 75% white / blue row, the yellow / ramp / red row, and
    /// the bottom row of 15% gray, black, 100% white and the PLUGE steps. The -2% PLUGE bar is
    /// below black, which 8-bit RGB can't carry, so it comes out at black like its neighbours.
    /// </summary>
    private static void SmpteHdBars(Canvas c)
    {
        int w = c.W, h = c.H;
        int d = (int)Math.Round(w / 8.0);
        int b = w - 2 * d;                       // width of the 4:3 area
        int X(double units) => d + (int)Math.Round(units * b / 7.0);
        int y1 = (int)Math.Round(h * 7 / 12.0), y2 = (int)Math.Round(h * 8 / 12.0), y3 = (int)Math.Round(h * 9 / 12.0);

        // Pattern 1: 75% bars
        c.Fill(0, 0, d, y1, Gray(40));
        var bars = Bars(75);
        for (int k = 0; k < 7; k++) c.Fill(X(k), 0, X(k + 1), y1, bars[k]);
        c.Fill(w - d, 0, w, y1, Gray(40));

        // Pattern 2
        c.Fill(0, y1, d, y2, new Rgb(0, 255, 255));
        c.Fill(X(0), y1, X(1), y2, White);
        c.Fill(X(1), y1, X(7), y2, Gray(75));
        c.Fill(w - d, y1, w, y2, new Rgb(0, 0, 255));

        // Pattern 3: ramp from black to white across the 4:3 area
        c.Fill(0, y2, d, y3, new Rgb(255, 255, 0));
        int r0 = X(0), r1 = X(7);
        for (int x = r0; x < r1; x++)
        {
            byte v = (byte)Math.Round(255.0 * (x - r0) / Math.Max(1, r1 - r0 - 1));
            c.Fill(x, y2, x + 1, y3, new Rgb(v, v, v));
        }
        c.Fill(w - d, y2, w, y3, new Rgb(255, 0, 0));

        // Pattern 4: black, white, black, PLUGE (-2, 0, +2, 0, +4 %), black
        c.Fill(0, y3, d, h, Gray(15));
        (double Units, Rgb Color)[] row =
        [
            (1.5, Black), (2, White), (5.0 / 6, Black),
            (1.0 / 3, Black), (1.0 / 3, Black), (1.0 / 3, Gray(2)), (1.0 / 3, Black), (1.0 / 3, Gray(4)),
            (1, Black),
        ];
        double at = 0;
        foreach (var (units, color) in row)
        {
            c.Fill(X(at), y3, X(at + units), h, color);
            at += units;
        }
        c.Fill(w - d, y3, w, h, Gray(15));
    }

    /// <summary>Eight full-height bars: white, yellow, cyan, green, magenta, red, blue, black.</summary>
    private static void FullFieldBars(Canvas c, double percent)
    {
        var bars = Bars(percent).Append(Black).ToArray();
        for (int k = 0; k < 8; k++)
            c.Fill((int)Math.Round(k * c.W / 8.0), 0, (int)Math.Round((k + 1) * c.W / 8.0), c.H, bars[k]);
    }

    /// <summary>
    /// White crosshatch on black, centred on the raster with 8 squares top to bottom, a circle
    /// touching top and bottom, a small centre circle, and a 1-pixel red line on the outermost
    /// pixels so any cropping or overscan shows.
    /// </summary>
    private static void Grid(Canvas c)
    {
        int w = c.W, h = c.H, t = LineWeight(h);
        c.Fill(0, 0, w, h, Black);
        double cell = h / 8.0, cx = w / 2.0, cy = h / 2.0;

        for (int k = -(int)Math.Floor(cx / cell); cx + k * cell <= w; k++)
            c.VLine(cx + k * cell, 0, h, t, White);
        for (int k = -(int)Math.Floor(cy / cell); cy + k * cell <= h; k++)
            c.HLine(cy + k * cell, 0, w, t, White);

        c.Ring(cx, cy, h / 2.0 - t, t, White);
        c.Ring(cx, cy, cell / 2, t, White);
        c.Border(1, EdgeRed);
    }

    /// <summary>
    /// Safe areas after SMPTE ST 2046-1: action safe 93% (white) and title safe 90% (yellow),
    /// the 4:3 centre cut (cyan), a centre cross, and a red line on the outermost pixels.
    /// The overlay labels each box.
    /// </summary>
    private static void SafeAreas(Canvas c)
    {
        int w = c.W, h = c.H, t = LineWeight(h);
        c.Fill(0, 0, w, h, Gray(10));
        var (action, title, four) = SafeAreaBoxes(w, h);
        if (four.X0 > 0)
        {
            c.Fill(four.X0, 0, four.X0 + t, h, new Rgb(0, 255, 255));
            c.Fill(four.X1 - t, 0, four.X1, h, new Rgb(0, 255, 255));
        }
        c.Outline(action.X0, action.Y0, action.X1, action.Y1, t, White);
        c.Outline(title.X0, title.Y0, title.X1, title.Y1, t, new Rgb(255, 255, 0));
        int arm = (int)Math.Round(h / 20.0);
        c.HLine(h / 2.0, w / 2 - arm, w / 2 + arm, t, White);
        c.VLine(w / 2.0, h / 2 - arm, h / 2 + arm, t, White);
        c.Border(1, EdgeRed);
    }

    public readonly record struct Box(int X0, int Y0, int X1, int Y1);

    public static (Box Action, Box Title, Box FourByThree) SafeAreaBoxes(int w, int h)
    {
        Box Inset(double fraction)
        {
            int dx = (int)Math.Round(w * (1 - fraction) / 2), dy = (int)Math.Round(h * (1 - fraction) / 2);
            return new(dx, dy, w - dx, h - dy);
        }
        int cut = (int)Math.Round((w - h * 4.0 / 3) / 2);
        return (Inset(0.93), Inset(0.90), new Box(Math.Max(0, cut), 0, w - Math.Max(0, cut), h));
    }

    /// <summary>A smooth black-to-white ramp on top and 11 steps of 10% below.</summary>
    private static void GrayRamp(Canvas c)
    {
        int w = c.W, h = c.H, half = h / 2;
        for (int x = 0; x < w; x++)
        {
            byte v = (byte)Math.Round(255.0 * x / Math.Max(1, w - 1));
            c.Fill(x, 0, x + 1, half, new Rgb(v, v, v));
        }
        for (int k = 0; k < 11; k++)
            c.Fill((int)Math.Round(k * w / 11.0), half, (int)Math.Round((k + 1) * w / 11.0), h, Gray(k * 10));
    }

    /// <summary>Draws the moving box into a finished frame.</summary>
    public static void FillRect(byte[] px, int w, int h, int x0, int y0, int x1, int y1, byte r, byte g, byte b) =>
        new Canvas(px, w, h).Fill(x0, y0, x1, y1, new Rgb(r, g, b));

    private sealed class Canvas(byte[] px, int w, int h)
    {
        public int W { get; } = w;
        public int H { get; } = h;

        public void Fill(int x0, int y0, int x1, int y1, Rgb c)
        {
            x0 = Math.Clamp(x0, 0, W); x1 = Math.Clamp(x1, 0, W);
            y0 = Math.Clamp(y0, 0, H); y1 = Math.Clamp(y1, 0, H);
            if (x1 <= x0 || y1 <= y0) return;
            int stride = W * 4, first = y0 * stride + x0 * 4, len = (x1 - x0) * 4;
            for (int i = first; i < first + len; i += 4)
            {
                px[i] = c.B;
                px[i + 1] = c.G;
                px[i + 2] = c.R;
                px[i + 3] = 255;
            }
            for (int y = y0 + 1; y < y1; y++) Buffer.BlockCopy(px, first, px, y * stride + x0 * 4, len);
        }

        public void VLine(double x, int y0, int y1, int t, Rgb c)
        {
            int x0 = (int)Math.Round(x - t / 2.0);
            Fill(Math.Clamp(x0, 0, W - t), y0, Math.Clamp(x0, 0, W - t) + t, y1, c);
        }

        public void HLine(double y, int x0, int x1, int t, Rgb c)
        {
            int y0 = (int)Math.Round(y - t / 2.0);
            Fill(x0, Math.Clamp(y0, 0, H - t), x1, Math.Clamp(y0, 0, H - t) + t, c);
        }

        public void Outline(int x0, int y0, int x1, int y1, int t, Rgb c)
        {
            Fill(x0, y0, x1, y0 + t, c);
            Fill(x0, y1 - t, x1, y1, c);
            Fill(x0, y0, x0 + t, y1, c);
            Fill(x1 - t, y0, x1, y1, c);
        }

        public void Border(int t, Rgb c) => Outline(0, 0, W, H, t, c);

        /// <summary>A circle outline with soft edges, blended over what's there.</summary>
        public void Ring(double cx, double cy, double radius, int t, Rgb c)
        {
            double outer = radius + t / 2.0 + 1;
            int x0 = Math.Max(0, (int)(cx - outer)), x1 = Math.Min(W, (int)Math.Ceiling(cx + outer));
            int y0 = Math.Max(0, (int)(cy - outer)), y1 = Math.Min(H, (int)Math.Ceiling(cy + outer));
            for (int y = y0; y < y1; y++)
            {
                double dy = y + 0.5 - cy;
                for (int x = x0; x < x1; x++)
                {
                    double dx = x + 0.5 - cx;
                    double a = Math.Clamp(t / 2.0 + 0.5 - Math.Abs(Math.Sqrt(dx * dx + dy * dy) - radius), 0, 1);
                    if (a <= 0) continue;
                    int i = (y * W + x) * 4;
                    px[i] = (byte)Math.Round(px[i] + (c.B - px[i]) * a);
                    px[i + 1] = (byte)Math.Round(px[i + 1] + (c.G - px[i + 1]) * a);
                    px[i + 2] = (byte)Math.Round(px[i + 2] + (c.R - px[i + 2]) * a);
                    px[i + 3] = 255;
                }
            }
        }
    }
}
