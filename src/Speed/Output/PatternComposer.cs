using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Threading;
using Speed.Core;

namespace Speed.Output;

/// <summary>Where the ident box, its two lines and the moving-box track sit, in pixels.</summary>
public sealed record PatternLayout(Rect Box, Rect? Line1, Rect? Line2, Rect? Track, double Weight)
{
    public static PatternLayout? For(int w, int h, PatternSettings s)
    {
        bool line1 = s.ShowIdent && s.Ident.Trim().Length > 0;
        bool line2 = s.ShowIdent;
        bool track = s.ShowMoving;
        if (!line1 && !line2 && !track) return null;

        double weight = PatternRenderer.LineWeight(h);
        double pad = Math.Round(h * 0.022), gap = Math.Round(h * 0.01);
        double h1 = line1 ? Math.Round(h * 0.066) : 0;
        double h2 = line2 ? Math.Round(h * 0.042) : 0;
        double ht = track ? Math.Max(4, Math.Round(h * 0.024)) : 0;
        int parts = (line1 ? 1 : 0) + (line2 ? 1 : 0) + (track ? 1 : 0);
        double boxW = Math.Round(w * (line1 || line2 ? 0.44 : 0.26));
        double boxH = pad * 2 + h1 + h2 + ht + gap * (parts - 1);
        var box = new Rect(Math.Round((w - boxW) / 2), Math.Round(h * 0.085), boxW, boxH);

        double y = box.Y + pad, x = box.X + pad, innerW = boxW - pad * 2;
        Rect? r1 = null, r2 = null, rt = null;
        if (line1) { r1 = new Rect(x, y, innerW, h1); y += h1 + gap; }
        if (line2) { r2 = new Rect(x, y, innerW, h2); y += h2 + gap; }
        if (track) rt = new Rect(x, y, innerW, ht);
        return new PatternLayout(box, r1, r2, rt, weight);
    }
}

/// <summary>
/// The text drawn over a pattern: the ident box (name, then format and clock) and, on the safe
/// areas pattern, a label on each box. Rendered off screen at full size with a clear background.
/// </summary>
public sealed class PatternOverlay : Control
{
    private static readonly FontFamily Sans = new("avares://JSPEED/Assets/Fonts#Geist");
    private static readonly FontFamily Mono = new("avares://JSPEED/Assets/Fonts#Geist Mono");
    private static readonly Typeface SansSemi = new(Sans, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface SansMedium = new(Sans, FontStyle.Normal, FontWeight.Medium);
    private static readonly Typeface MonoRegular = new(Mono, FontStyle.Normal, FontWeight.Normal);
    private static readonly IBrush Black = new ImmutableSolidColorBrush(Colors.Black);
    private static readonly IBrush White = new ImmutableSolidColorBrush(Colors.White);
    private static readonly IBrush Gray = new ImmutableSolidColorBrush(Color.Parse("#BFBFBF"));
    private static readonly IBrush TrackFill = new ImmutableSolidColorBrush(Color.Parse("#262626"));
    private static readonly IBrush Yellow = new ImmutableSolidColorBrush(Color.Parse("#FFFF00"));
    private static readonly IBrush Cyan = new ImmutableSolidColorBrush(Color.Parse("#00FFFF"));

    public int FrameWidth { get; set; }
    public int FrameHeight { get; set; }
    public PatternSettings Settings { get; set; } = new();
    public string ModeText { get; set; } = "";
    public string Clock { get; set; } = "";

    private static FormattedText Text(string text, Typeface face, double size, IBrush brush, double maxWidth)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, Math.Max(1, size), brush)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        return ft;
    }

    public override void Render(DrawingContext dc)
    {
        int w = FrameWidth, h = FrameHeight;
        if (w <= 0 || h <= 0) return;

        if (Settings.Kind == TestPatternKind.SafeAreas)
        {
            var (action, title, four) = PatternRenderer.SafeAreaBoxes(w, h);
            double size = h * 0.024, inset = PatternRenderer.LineWeight(h) + h * 0.008;
            var a = Text("Action safe 93%", SansMedium, size, White, w);
            dc.DrawText(a, new Point(action.X0 + inset, action.Y0 + inset * 0.6));
            var t = Text("Title safe 90%", SansMedium, size, Yellow, w);
            dc.DrawText(t, new Point(title.X0 + inset, title.Y1 - inset * 0.6 - t.Height));
            if (four.X0 > 0)
            {
                var f = Text("4:3", SansMedium, size, Cyan, w);
                dc.DrawText(f, new Point(four.X0 + inset, h / 2.0 + inset));
            }
        }

        if (PatternLayout.For(w, h, Settings) is not { } layout) return;
        dc.DrawRectangle(Black, new Pen(White, layout.Weight), layout.Box.Deflate(layout.Weight / 2));
        if (layout.Line1 is { } r1)
        {
            var t = Text(Settings.Ident.Trim(), SansSemi, r1.Height * 0.76, White, r1.Width);
            dc.DrawText(t, new Point(r1.Center.X - t.Width / 2, r1.Center.Y - t.Height / 2));
        }
        if (layout.Line2 is { } r2)
        {
            var line = string.IsNullOrEmpty(ModeText) ? Clock : $"{ModeText}   {Clock}";
            var t = Text(line, MonoRegular, r2.Height * 0.72, Gray, r2.Width);
            dc.DrawText(t, new Point(r2.Center.X - t.Width / 2, r2.Center.Y - t.Height / 2));
        }
        if (layout.Track is { } rt) dc.FillRectangle(TrackFill, rt);
    }
}

/// <summary>
/// Builds test pattern frames at one size. The pattern is drawn once; the ident box is redrawn
/// when its text or the clock changes; the moving box is added to every frame.
/// </summary>
public sealed class PatternComposer
{
    private readonly byte[] _pattern, _base, _frame, _overlay;
    private readonly PatternOverlay _overlayView = new();
    private TestPatternKind? _patternKind;
    private string? _baseKey;

    public PatternComposer(int width, int height)
    {
        Width = width;
        Height = height;
        int bytes = width * height * 4;
        _pattern = new byte[bytes];
        _base = new byte[bytes];
        _frame = new byte[bytes];
        _overlay = new byte[bytes];
        _overlayView.FrameWidth = width;
        _overlayView.FrameHeight = height;
    }

    public int Width { get; }
    public int Height { get; }

    /// <param name="seconds">A steadily rising time in seconds, for the moving box.</param>
    public byte[] Compose(PatternSettings s, string modeText, double seconds, DateTime now)
    {
        if (_patternKind != s.Kind)
        {
            PatternRenderer.Render(_pattern, Width, Height, s.Kind);
            _patternKind = s.Kind;
            _baseKey = null;
        }

        var clock = s.ShowIdent ? now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "";
        var key = $"{s.Kind}|{s.ShowIdent}|{s.ShowMoving}|{s.Ident}|{modeText}|{clock}";
        if (key != _baseKey)
        {
            BuildBase(s, modeText, clock);
            _baseKey = key;
        }

        Buffer.BlockCopy(_base, 0, _frame, 0, _frame.Length);
        if (s.ShowMoving && PatternLayout.For(Width, Height, s)?.Track is { } track)
        {
            // Back and forth across the track every 4 seconds.
            double phase = seconds % 4 / 4, u = phase < 0.5 ? phase * 2 : 2 - phase * 2;
            int size = (int)track.Height;
            int x = (int)Math.Round(track.X + u * (track.Width - size));
            PatternRenderer.FillRect(_frame, Width, Height, x, (int)track.Y, x + size, (int)track.Y + size, 255, 255, 255);
        }
        return _frame;
    }

    private void BuildBase(PatternSettings s, string modeText, string clock)
    {
        Buffer.BlockCopy(_pattern, 0, _base, 0, _base.Length);
        if (!s.ShowIdent && !s.ShowMoving && s.Kind != TestPatternKind.SafeAreas) return;

        _overlayView.Settings = s;
        _overlayView.ModeText = modeText;
        _overlayView.Clock = clock;
        _overlayView.Measure(new Size(Width, Height));
        _overlayView.Arrange(new Rect(0, 0, Width, Height));

        // A fresh bitmap each time, so nothing from the last overlay is left behind.
        using var bitmap = new RenderTargetBitmap(new PixelSize(Width, Height), new Vector(96, 96));
        bitmap.Render(_overlayView);
        var handle = GCHandle.Alloc(_overlay, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, Width, Height), handle.AddrOfPinnedObject(), _overlay.Length, Width * 4);
        }
        finally
        {
            handle.Free();
        }
        bool rgba = bitmap.Format is { } format && format == PixelFormat.Rgba8888;

        // Premultiplied "over": out = overlay + base × (1 − alpha).
        for (int i = 0; i < _overlay.Length; i += 4)
        {
            int a = _overlay[i + 3];
            if (a == 0) continue;
            byte b = _overlay[rgba ? i + 2 : i], g = _overlay[i + 1], r = _overlay[rgba ? i : i + 2];
            int keep = 255 - a;
            _base[i] = (byte)Math.Min(255, b + (_base[i] * keep + 127) / 255);
            _base[i + 1] = (byte)Math.Min(255, g + (_base[i + 1] * keep + 127) / 255);
            _base[i + 2] = (byte)Math.Min(255, r + (_base[i + 2] * keep + 127) / 255);
            _base[i + 3] = 255;
        }
    }
}

/// <summary>Sends the test pattern to the bridge's second output, with optional tone.</summary>
public sealed class PatternPump
{
    private readonly OutputSlot _slot = DeckLinkOutput.Pattern;
    private readonly Stopwatch _clock = new();
    private PatternComposer? _composer;
    private DispatcherTimer? _timer;
    private PatternSettings _settings = new();
    private DeckLinkMode? _mode;

    public bool Start(DeckLinkDevice device, DeckLinkMode mode, PatternSettings settings)
    {
        Stop();
        // Audio is always on for this output, silent until a tone is chosen, so the tone
        // can be switched without restarting the output.
        if (!_slot.Start(device, mode, audio: true)) return false;
        _settings = settings;
        _mode = mode;
        _composer = new PatternComposer(mode.Width, mode.Height);
        ApplyTone();
        _clock.Restart();

        // Smooth enough for the moving box without loading the computer: up to 60 fps in HD, 30 in UHD.
        var fps = Math.Clamp(mode.FramesPerSecond, 1, mode.Height > 1080 ? 30 : 60);
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1 / fps), DispatcherPriority.Render, (_, _) => SendFrame());
        _timer.Start();
        SendFrame();
        return true;
    }

    public void ApplyTone() => _slot.SetTone(_settings.Tone, 1000, _settings.ToneLevel);

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
        _composer = null;
        _slot.Stop();
    }

    private void SendFrame()
    {
        if (_composer == null || _mode == null) return;
        var frame = _composer.Compose(_settings, _mode.Name, _clock.Elapsed.TotalSeconds, DateTime.Now);
        _slot.Submit(frame, _composer.Width, _composer.Height);
    }
}
