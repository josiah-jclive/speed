using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Speed.Core;
using Speed.Devices;
using Speed.Output;

namespace Speed.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IOutputSource
{
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _take = new();
    private readonly OutputPump _pump = new();
    private int _takeRecorders;

    public MainViewModel()
    {
        Settings = AppSettings.Load();
        Recorders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoRecorders));
        foreach (var config in Settings.Recorders) Attach(RecorderFactory.Create(config));
        Encoders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasEncoders));
        foreach (var config in Settings.Encoders) AttachEncoder(new StreamingEncoder(config));
        _status = GroupStatus.Compute(Recorders);
        StartupRegistration.Apply(Settings.StartWithWindows);

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Refresh());
        _timer.Start();

        RefreshOutputDevices();
        if (Settings.StartOutputOnLaunch && SelectedDevice != null && SelectedMode != null) StartOutput();
        if (Settings.Pattern.StartOnLaunch && PatternDevice != null && PatternMode != null) StartPattern();
    }

    public AppSettings Settings { get; }
    public ObservableCollection<Recorder> Recorders { get; } = new();
    public ObservableCollection<LogEntry> Log => AppLog.Entries;
    public bool HasNoRecorders => Recorders.Count == 0;
    public ObservableCollection<StreamingEncoder> Encoders { get; } = new();
    public bool HasEncoders => Encoders.Count > 0;

    // ---------- Group status ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordAllEnabled))]
    private bool _armed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingState), nameof(IsAttentionState), nameof(IsReadyState))]
    private GroupStatus _status;

    [ObservableProperty]
    private string _takeLengthText = "00:00:00";

    [ObservableProperty]
    private bool _takeRunning;

    public bool IsRecordingState => Status.Level == StatusLevel.Recording;
    public bool IsAttentionState => Status.Level == StatusLevel.Attention;
    public bool IsReadyState => Status.Level is StatusLevel.Ready or StatusLevel.Idle;

    public bool RecordAllEnabled => Armed || !Settings.RequireArm;
    public bool RequireArm => Settings.RequireArm;

    public string TitleName => string.IsNullOrWhiteSpace(Settings.ProductionName) ? "" : Settings.ProductionName;

    /// <summary>Raised when the icon state changes, so the window can swap its icon.</summary>
    public event Action<StatusLevel>? IconLevelChanged;
    private StatusLevel _iconLevel = (StatusLevel)(-1);

    // IOutputSource
    public string ProductionName => Settings.ProductionName;
    public bool ShowTakeLength => Settings.ShowTakeLength;
    public bool ShowTimeOfDay => Settings.ShowTimeOfDay;
    public bool ShowDate => Settings.ShowDate;
    public IReadOnlyList<Recorder> OutputRecorders => Recorders;
    public IReadOnlyList<StreamingEncoder> OutputEncoders => Encoders;

    private void Refresh()
    {
        foreach (var r in Recorders)
        {
            bool low = r.IsOnline && (
                (r.MediaTimeLeft is { } left && left.TotalMinutes < Settings.LowMediaMinutes) ||
                (r.MediaPercentFree is { } pct && pct < Settings.LowMediaPercent));
            if (r.MediaLow != low) r.MediaLow = low;
        }

        var status = GroupStatus.Compute(Recorders);
        if (status != Status) Status = status;

        // The take clock runs while anything in the group is recording.
        if (status.Recording > 0 && !_take.IsRunning)
        {
            _take.Restart();
            TakeRunning = true;
        }
        else if (status.Recording == 0 && _take.IsRunning)
        {
            _take.Stop();
            TakeRunning = false;
            AppLog.Info($"Take ended after {TakeLengthText}.");
        }
        if (status.Recording != _takeRecorders) _takeRecorders = status.Recording;
        var t = _take.Elapsed;
        TakeLengthText = $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";

        if (status.IconLevel != _iconLevel)
        {
            _iconLevel = status.IconLevel;
            IconLevelChanged?.Invoke(_iconLevel);
        }

        UpdateOutputStatus();
    }

    // ---------- Recording ----------

    [RelayCommand]
    private void ToggleArm() => Armed = !Armed;

    [RelayCommand]
    private async Task RecordAll()
    {
        if (!RecordAllEnabled)
        {
            AppLog.Warn("Arm record first. Record all is ignored while disarmed.");
            return;
        }
        var group = Recorders.Where(r => r.IncludeInGroup).ToList();
        if (group.Count == 0)
        {
            AppLog.Warn("No recorders are in the record group.");
            return;
        }
        foreach (var r in group) r.FailedToStart = false;
        AppLog.Info($"Record all sent to {group.Count} recorder{(group.Count == 1 ? "" : "s")}.");
        await Task.WhenAll(group.Select(r => r.RecordAsync()));
        await CheckStartedAsync(group);
    }

    [RelayCommand]
    private async Task StopAll()
    {
        var group = Recorders.Where(r => r.IncludeInGroup).ToList();
        AppLog.Info($"Stop all sent to {group.Count} recorder{(group.Count == 1 ? "" : "s")}.");
        foreach (var r in group) r.FailedToStart = false;
        await Task.WhenAll(group.Select(r => r.StopAsync()));
        if (Settings.DisarmAfterStop) Armed = false;
    }

    [RelayCommand]
    private async Task RecordOne(Recorder recorder)
    {
        if (!RecordAllEnabled)
        {
            AppLog.Warn("Arm record first.");
            return;
        }
        recorder.FailedToStart = false;
        await recorder.RecordAsync();
        await CheckStartedAsync([recorder]);
    }

    [RelayCommand]
    private async Task StopOne(Recorder recorder)
    {
        recorder.FailedToStart = false;
        await recorder.StopAsync();
    }

    private async Task CheckStartedAsync(IReadOnlyList<Recorder> sent)
    {
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, Settings.StartCheckSeconds)));
        var missing = sent.Where(r => !r.IsRecording).ToList();
        foreach (var r in missing)
        {
            r.FailedToStart = true;
            var reason = !r.IsOnline ? "it isn't connected" : r.MediaText.StartsWith("Full") ? "its media is full" : "no reason was reported";
            AppLog.Warn($"{r.Name} didn't start recording within {Settings.StartCheckSeconds} seconds ({reason}).");
        }
        if (missing.Count == 0 && sent.Count > 1)
            AppLog.Info($"{(sent.Count == Recorders.Count(r => r.IncludeInGroup) ? "All" : sent.Count.ToString())} recorders are recording.");
    }

    // ---------- Recorder list ----------

    public void AddRecorder(RecorderConfig config)
    {
        Settings.Recorders.Add(config);
        Settings.Save();
        Attach(RecorderFactory.Create(config));
        AppLog.Info($"Added {config.Name}.");
    }

    [RelayCommand]
    private async Task RemoveRecorder(Recorder recorder)
    {
        Recorders.Remove(recorder);
        Settings.Recorders.Remove(recorder.Config);
        Settings.Save();
        await recorder.ShutdownAsync();
        AppLog.Info($"Removed {recorder.Name}.");
    }

    public void RenameRecorder(Recorder recorder, string name)
    {
        var old = recorder.Name;
        recorder.Name = name;
        if (recorder.Name != old) AppLog.Info($"Renamed {old} to {recorder.Name}.");
    }

    /// <summary>
    /// Moves a recorder in the list. The order is the order of the cards and of the
    /// rows or tiles on the program output, and it's saved.
    /// </summary>
    public void MoveRecorder(Recorder recorder, int to)
    {
        int from = Recorders.IndexOf(recorder);
        if (from < 0) return;
        to = Math.Clamp(to, 0, Recorders.Count - 1);
        if (from == to) return;
        Recorders.Move(from, to);
        Settings.Recorders.Clear();
        Settings.Recorders.AddRange(Recorders.Select(r => r.Config));
        Settings.Save();
    }

    private void Attach(Recorder recorder)
    {
        recorder.ConfigChanged += Settings.Save;
        Recorders.Add(recorder);
        recorder.Start();
    }

    // ---------- Encoders ----------

    public void AddEncoder(EncoderConfig config)
    {
        Settings.Encoders.Add(config);
        Settings.Save();
        AttachEncoder(new StreamingEncoder(config));
        AppLog.Info($"Added encoder {config.Name}.");
    }

    public async Task UpdateEncoderAsync(StreamingEncoder encoder, EncoderConfig edited)
    {
        await encoder.ApplyAsync(edited);
        Settings.Save();
        AppLog.Info($"Updated encoder {encoder.Name}: {edited.Keys.Count} stream key{(edited.Keys.Count == 1 ? "" : "s")}.");
    }

    public async Task RemoveEncoderAsync(StreamingEncoder encoder)
    {
        Encoders.Remove(encoder);
        Settings.Encoders.Remove(encoder.Config);
        Settings.Save();
        await encoder.ShutdownAsync();
        AppLog.Info($"Removed encoder {encoder.Name}.");
    }

    private void AttachEncoder(StreamingEncoder encoder)
    {
        encoder.ConfigChanged += Settings.Save;
        Encoders.Add(encoder);
        encoder.Start();
    }

    public void SaveSettings()
    {
        Settings.Save();
        StartupRegistration.Apply(Settings.StartWithWindows);
        OnPropertyChanged(nameof(TitleName));
        OnPropertyChanged(nameof(RecordAllEnabled));
        OnPropertyChanged(nameof(RequireArm));
        Refresh();
    }

    // ---------- Program output ----------

    public ObservableCollection<DeckLinkDevice> OutputDevices { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputModes))]
    private DeckLinkDevice? _selectedDevice;

    [ObservableProperty]
    private DeckLinkMode? _selectedMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRescan))]
    private bool _outputRunning;

    [ObservableProperty]
    private string _outputStatus = "Not started";

    [ObservableProperty]
    private bool _outputHealthy;

    public IReadOnlyList<DeckLinkMode> OutputModes => SelectedDevice?.Modes ?? Array.Empty<DeckLinkMode>();

    public string? OutputUnavailable => DeckLinkOutput.Unavailable;

    partial void OnSelectedDeviceChanged(DeckLinkDevice? value)
    {
        SelectedMode = value?.Modes.FirstOrDefault(m => m.Name == Settings.OutputMode)
                       ?? value?.Modes.FirstOrDefault(m => m.Width == 1920 && m.Height == 1080)
                       ?? value?.Modes.FirstOrDefault();
    }

    /// <summary>Devices are only looked for again while neither output is running.</summary>
    public bool CanRescan => !OutputRunning && !PatternRunning;

    [RelayCommand]
    private void RefreshOutputDevices()
    {
        if (DeckLinkOutput.AnyRunning) return;
        OutputDevices.Clear();
        foreach (var d in DeckLinkOutput.Discover()) OutputDevices.Add(d);
        SelectedDevice = OutputDevices.FirstOrDefault(d => d.Name == Settings.OutputDevice) ?? OutputDevices.FirstOrDefault();
        // The pattern defaults to a device the program output isn't using.
        PatternDevice = OutputDevices.FirstOrDefault(d => d.Name == Settings.Pattern.Device)
                        ?? OutputDevices.FirstOrDefault(d => d != SelectedDevice)
                        ?? OutputDevices.FirstOrDefault();
        OnPropertyChanged(nameof(OutputUnavailable));
    }

    [RelayCommand]
    private void ToggleOutput()
    {
        if (OutputRunning) StopOutput();
        else StartOutput();
    }

    private void StartOutput()
    {
        if (SelectedDevice is not { } device || SelectedMode is not { } mode)
        {
            AppLog.Warn("Choose an output device and format first.");
            return;
        }
        if (!DeckLinkOutput.Program.Start(device, mode)) return;
        _pump.Start(this, mode);
        OutputRunning = true;
        Settings.OutputDevice = device.Name;
        Settings.OutputMode = mode.Name;
        Settings.Save();
    }

    private void StopOutput()
    {
        _pump.Stop();
        DeckLinkOutput.Program.Stop();
        OutputRunning = false;
    }

    private long _lastLate;

    private void UpdateOutputStatus()
    {
        UpdatePatternStatus();
        if (!OutputRunning)
        {
            OutputStatus = OutputUnavailable ?? "Not started";
            OutputHealthy = false;
            return;
        }
        var late = DeckLinkOutput.Program.LateFrames;
        OutputHealthy = late == _lastLate;
        OutputStatus = late == 0 ? "Sending, no dropped frames" : $"Sending, {late} late or dropped frame{(late == 1 ? "" : "s")}";
        _lastLate = late;
    }

    // ---------- Test pattern ----------

    public sealed record PatternChoice(TestPatternKind Kind, string Name)
    {
        public override string ToString() => Name;
    }

    public sealed record ToneChoice(ToneMode Mode, double Dbfs, string Name)
    {
        public override string ToString() => Name;
    }

    public IReadOnlyList<PatternChoice> PatternKinds { get; } =
        Enum.GetValues<TestPatternKind>().Select(k => new PatternChoice(k, PatternSettings.KindName(k))).ToList();

    public IReadOnlyList<ToneChoice> ToneChoices { get; } =
    [
        new(ToneMode.Off, -20, "Off"),
        new(ToneMode.Tone, -20, "1 kHz at -20 dBFS"),
        new(ToneMode.ToneWithIdent, -20, "1 kHz at -20 dBFS, left ident"),
        new(ToneMode.Tone, -18, "1 kHz at -18 dBFS"),
        new(ToneMode.ToneWithIdent, -18, "1 kHz at -18 dBFS, left ident"),
    ];

    /// <summary>Which tab of the output column is showing; view state only.</summary>
    [ObservableProperty]
    private bool _showPatternPanel;

    private readonly PatternPump _patternPump = new();
    private readonly Stopwatch _patternClock = Stopwatch.StartNew();
    private PatternComposer? _previewComposer;
    private long _lastPatternLate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PatternModes))]
    private DeckLinkDevice? _patternDevice;

    [ObservableProperty]
    private DeckLinkMode? _patternMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRescan), nameof(PatternButtonText))]
    private bool _patternRunning;

    [ObservableProperty]
    private string _patternStatus = "Not started";

    [ObservableProperty]
    private bool _patternHealthy;

    public IReadOnlyList<DeckLinkMode> PatternModes => PatternDevice?.Modes ?? Array.Empty<DeckLinkMode>();
    public string PatternButtonText => PatternRunning ? "Stop pattern" : "Start pattern";

    partial void OnPatternDeviceChanged(DeckLinkDevice? value)
    {
        PatternMode = value?.Modes.FirstOrDefault(m => m.Name == Settings.Pattern.Mode)
                      ?? value?.Modes.FirstOrDefault(m => m.Width == 1920 && m.Height == 1080)
                      ?? value?.Modes.FirstOrDefault();
    }

    public PatternChoice SelectedPatternKind
    {
        get => PatternKinds.First(k => k.Kind == Settings.Pattern.Kind);
        set
        {
            if (value == null || value.Kind == Settings.Pattern.Kind) return;
            Settings.Pattern.Kind = value.Kind;
            PatternSettingChanged();
        }
    }

    public bool PatternShowIdent
    {
        get => Settings.Pattern.ShowIdent;
        set
        {
            if (value == Settings.Pattern.ShowIdent) return;
            Settings.Pattern.ShowIdent = value;
            PatternSettingChanged();
        }
    }

    public bool PatternShowMoving
    {
        get => Settings.Pattern.ShowMoving;
        set
        {
            if (value == Settings.Pattern.ShowMoving) return;
            Settings.Pattern.ShowMoving = value;
            PatternSettingChanged();
        }
    }

    public ToneChoice SelectedTone
    {
        get => ToneChoices.FirstOrDefault(t => t.Mode == Settings.Pattern.Tone &&
                                               (t.Mode == ToneMode.Off || t.Dbfs == Settings.Pattern.ToneLevel))
               ?? ToneChoices[0];
        set
        {
            if (value == null || value == SelectedTone) return;
            Settings.Pattern.Tone = value.Mode;
            Settings.Pattern.ToneLevel = value.Dbfs;
            _patternPump.ApplyTone();
            PatternSettingChanged();
            if (PatternRunning) AppLog.Info($"Test pattern tone: {value.Name}.");
        }
    }

    private void PatternSettingChanged([System.Runtime.CompilerServices.CallerMemberName] string? property = null)
    {
        Settings.Save();
        OnPropertyChanged(property);
    }

    [RelayCommand]
    private void TogglePattern()
    {
        if (PatternRunning) StopPattern();
        else StartPattern();
    }

    private void StartPattern()
    {
        if (PatternDevice is not { } device || PatternMode is not { } mode)
        {
            AppLog.Warn("Choose a device and format for the test pattern first.");
            return;
        }
        if (!_patternPump.Start(device, mode, Settings.Pattern)) return;
        PatternRunning = true;
        _lastPatternLate = 0;
        Settings.Pattern.Device = device.Name;
        Settings.Pattern.Mode = mode.Name;
        Settings.Save();
    }

    private void StopPattern()
    {
        _patternPump.Stop();
        PatternRunning = false;
    }

    private void UpdatePatternStatus()
    {
        if (!PatternRunning)
        {
            PatternStatus = OutputUnavailable ?? "Not started";
            PatternHealthy = false;
            return;
        }
        var slot = DeckLinkOutput.Pattern;
        var late = slot.LateFrames;
        PatternHealthy = late == _lastPatternLate;
        _lastPatternLate = late;
        var tone = Settings.Pattern.Tone == ToneMode.Off ? "no tone" : !slot.HasAudio ? "no audio on this device" : "tone on";
        PatternStatus = $"Sending on {slot.Device?.Name}, {slot.CurrentMode?.Name}, {tone}" +
                        (late == 0 ? "" : $", {late} late or dropped frame{(late == 1 ? "" : "s")}");
    }

    /// <summary>The small live preview of the pattern, redrawn a few times a second by the window.</summary>
    public WriteableBitmap PatternPreview { get; } =
        new(new PixelSize(480, 270), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    public void UpdatePatternPreview()
    {
        _previewComposer ??= new PatternComposer(480, 270);
        var modeText = (PatternRunning ? DeckLinkOutput.Pattern.CurrentMode : PatternMode)?.Name ?? "";
        var px = _previewComposer.Compose(Settings.Pattern, modeText, _patternClock.Elapsed.TotalSeconds, DateTime.Now);
        using var fb = PatternPreview.Lock();
        int row = _previewComposer.Width * 4;
        for (int y = 0; y < _previewComposer.Height; y++)
            Marshal.Copy(px, y * row, fb.Address + y * fb.RowBytes, row);
    }

    public async Task ShutdownAsync()
    {
        _timer.Stop();
        StopOutput();
        StopPattern();
        DeckLinkOutput.Shutdown();
        await Task.WhenAll(Recorders.Select(r => r.ShutdownAsync())
            .Concat(Encoders.Select(e => e.ShutdownAsync())));
        Settings.Save();
    }
}
