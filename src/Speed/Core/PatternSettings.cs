namespace Speed.Core;

public enum TestPatternKind
{
    SmpteHdBars,
    Bars75,
    Bars100,
    Grid,
    SafeAreas,
    GrayRamp,
    Black,
    White,
    Gray50,
    Red,
    Green,
    Blue,
}

/// <summary>Embedded audio on the test pattern output. Values match the bridge.</summary>
public enum ToneMode { Off = 0, Tone = 1, ToneWithIdent = 2 }

/// <summary>The test pattern output: where it goes and what it shows.</summary>
public sealed class PatternSettings
{
    public string? Device { get; set; }
    public string? Mode { get; set; }
    public TestPatternKind Kind { get; set; } = TestPatternKind.SmpteHdBars;

    /// <summary>The label in the ident box, for example "JC LIVE · Screen A".</summary>
    public string Ident { get; set; } = "JC LIVE";
    public bool ShowIdent { get; set; } = true;
    /// <summary>A small box that sweeps back and forth, so a live feed can be told from a frozen frame.</summary>
    public bool ShowMoving { get; set; } = true;

    public ToneMode Tone { get; set; } = ToneMode.Off;
    public double ToneLevel { get; set; } = -20;

    public bool StartOnLaunch { get; set; }

    public static string KindName(TestPatternKind kind) => kind switch
    {
        TestPatternKind.SmpteHdBars => "HD color bars (SMPTE RP 219)",
        TestPatternKind.Bars75 => "75% color bars",
        TestPatternKind.Bars100 => "100% color bars",
        TestPatternKind.Grid => "Grid and circle",
        TestPatternKind.SafeAreas => "Safe areas and framing",
        TestPatternKind.GrayRamp => "Grayscale ramp and steps",
        TestPatternKind.Black => "Black",
        TestPatternKind.White => "White (100%)",
        TestPatternKind.Gray50 => "Gray (50%)",
        TestPatternKind.Red => "Red",
        TestPatternKind.Green => "Green",
        TestPatternKind.Blue => "Blue",
        _ => kind.ToString(),
    };
}
