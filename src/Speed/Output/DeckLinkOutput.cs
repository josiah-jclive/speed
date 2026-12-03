using System.Runtime.InteropServices;
using System.Text;
using Speed.Core;

namespace Speed.Output;

public sealed record DeckLinkMode(string Name, int Width, int Height, long FrameDuration, long TimeScale, uint Id)
{
    public double FramesPerSecond => FrameDuration > 0 ? (double)TimeScale / FrameDuration : 0;
    public override string ToString() => Name;
}

public sealed record DeckLinkDevice(int Index, string Name, IReadOnlyList<DeckLinkMode> Modes)
{
    public override string ToString() => Name;
}

/// <summary>
/// Talks to the native speed_decklink bridge shipped next to the app. The bridge runs two
/// outputs side by side, each on its own device: the program output and the test pattern.
/// </summary>
public static partial class DeckLinkOutput
{
    internal const string Lib = "speed_decklink";

    [LibraryImport(Lib)] private static partial int spd_init();
    [LibraryImport(Lib)] private static partial int spd_device_name(int device, byte[] buffer, int length);
    [LibraryImport(Lib)] private static partial int spd_mode_count(int device);
    [LibraryImport(Lib)] private static partial int spd_mode_info(int device, int mode, byte[] name, int nameLength,
        out int width, out int height, out long frameDuration, out long timeScale, out uint modeId);
    [LibraryImport(Lib)] private static partial void spd_shutdown();

    public static OutputSlot Program { get; } = new(0, "Program output");
    public static OutputSlot Pattern { get; } = new(1, "Test pattern");

    public static bool AnyRunning => Program.IsRunning || Pattern.IsRunning;

    /// <summary>Why output isn't available, or null when the bridge and driver are present.</summary>
    public static string? Unavailable { get; private set; }

    public static IReadOnlyList<DeckLinkDevice> Discover()
    {
        try
        {
            int count = spd_init();
            if (count < 0)
            {
                Unavailable = "Install Blackmagic Desktop Video to use UltraStudio output.";
                return Array.Empty<DeckLinkDevice>();
            }
            Unavailable = count == 0 ? "No UltraStudio or DeckLink device found." : null;
            var devices = new List<DeckLinkDevice>();
            for (int d = 0; d < count; d++)
            {
                var nameBuf = new byte[256];
                spd_device_name(d, nameBuf, nameBuf.Length);
                var modes = new List<DeckLinkMode>();
                int modeCount = spd_mode_count(d);
                for (int m = 0; m < modeCount; m++)
                {
                    var modeBuf = new byte[128];
                    if (spd_mode_info(d, m, modeBuf, modeBuf.Length, out var w, out var h, out var dur, out var scale, out var id) != 0)
                        modes.Add(new DeckLinkMode(Text(modeBuf), w, h, dur, scale, id));
                }
                devices.Add(new DeckLinkDevice(d, Text(nameBuf), modes));
            }
            return devices;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Unavailable = "This build doesn't include the UltraStudio output bridge.";
            return Array.Empty<DeckLinkDevice>();
        }
    }

    public static void Shutdown()
    {
        try
        {
            Program.Stop();
            Pattern.Stop();
            if (Unavailable == null) spd_shutdown();
        }
        catch { }
    }

    private static string Text(byte[] buffer)
    {
        int end = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
    }
}

/// <summary>One of the bridge's outputs.</summary>
public sealed partial class OutputSlot
{
    [LibraryImport(DeckLinkOutput.Lib)] private static partial int spd_slot_start(int slot, int device, uint modeId, int audio);
    [LibraryImport(DeckLinkOutput.Lib)] private static partial void spd_slot_submit(int slot, byte[] bgra, int width, int height, int rowBytes);
    [LibraryImport(DeckLinkOutput.Lib)] private static partial void spd_slot_stop(int slot);
    [LibraryImport(DeckLinkOutput.Lib)] private static partial long spd_slot_late_frames(int slot);
    [LibraryImport(DeckLinkOutput.Lib)] private static partial int spd_slot_has_audio(int slot);
    [LibraryImport(DeckLinkOutput.Lib)] private static partial void spd_slot_set_tone(int slot, int mode, double frequency, double levelDbfs);

    private readonly int _slot;

    internal OutputSlot(int slot, string label)
    {
        _slot = slot;
        Label = label;
    }

    public string Label { get; }
    public bool IsRunning { get; private set; }
    public DeckLinkDevice? Device { get; private set; }
    public DeckLinkMode? CurrentMode { get; private set; }

    /// <summary>True when the slot is sending embedded audio (the device accepted it).</summary>
    public bool HasAudio => IsRunning && spd_slot_has_audio(_slot) != 0;

    public bool Start(DeckLinkDevice device, DeckLinkMode mode, bool audio = false)
    {
        Stop();
        int result = spd_slot_start(_slot, device.Index, mode.Id, audio ? 1 : 0);
        if (result != 0)
        {
            var why = result switch
            {
                3 => "the device wouldn't accept that video format",
                4 => "it couldn't allocate video frames",
                5 => "playback wouldn't start",
                6 => "that device is already in use by the other output. Choose another device, or the other half of a Duo or Quad card",
                _ => $"error {result}",
            };
            AppLog.Warn($"{Label} didn't start on {device.Name}: {why}.");
            return false;
        }
        IsRunning = true;
        Device = device;
        CurrentMode = mode;
        AppLog.Info($"{Label} started on {device.Name}, {mode.Name}.");
        if (audio && !HasAudio) AppLog.Warn($"{device.Name} didn't accept embedded audio, so the {Label.ToLowerInvariant()} has no tone.");
        return true;
    }

    public void Submit(byte[] bgra, int width, int height)
    {
        if (IsRunning) spd_slot_submit(_slot, bgra, width, height, width * 4);
    }

    /// <summary>Sets the embedded audio: silence, a continuous tone, or tone with a left-channel ident.</summary>
    public void SetTone(ToneMode mode, double frequency, double levelDbfs)
    {
        if (IsRunning) spd_slot_set_tone(_slot, (int)mode, frequency, levelDbfs);
    }

    public long LateFrames => IsRunning ? spd_slot_late_frames(_slot) : 0;

    public void Stop()
    {
        if (!IsRunning) return;
        spd_slot_stop(_slot);
        IsRunning = false;
        Device = null;
        CurrentMode = null;
        AppLog.Info($"{Label} stopped.");
    }
}
