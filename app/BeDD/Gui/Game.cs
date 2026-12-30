using System.Drawing;
using System.Globalization;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Gui;

internal enum GameStatusKind
{
    Idle,
    Active,
    Bad,
}

// One game the manager shows. The fields above "UI thread only" are written by GameMonitor under
// its lock and read by the window under the same lock.
internal sealed class Game(GameEndpoint endpoint)
{
    public GameEndpoint Endpoint { get; } = endpoint;
    public int Pid => Endpoint.Pid;

    public GameClient? Client;
    public event Action<Game>? PreviewEligibilityChanged;
    public bool Connected
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            ResetPreviewSample();
            PreviewEligibilityChanged?.Invoke(this);
        }
    }
    public bool Attached;
    public string AttachNote = "";
    public nint Hwnd;
    public Size ClientSize;
    public long Synthetic = -1;
    public int Clients;
    public int Failures;
    public DateTime Started = DateTime.Now;
    public DateTime LastInput = DateTime.MinValue;
    public bool Closing;
    // The game's sound plays on this PC (the user turned it on; the game reports "audio").
    public bool Audio;
    // The game holds the mouse (in a world): the pointer is hidden while the user controls it.
    public bool Grabbed;
    // The user controls this game (the window's keyboard and mouse go to it).
    public bool Controlled;
    // Android previews use the device serial even when the emulator has a window.
    public bool IsAndroid;
    public string Serial = "";
    public string AndroidMode = "";
    public string PreviewMode = "";
    public string BridgeMode = "";
    public bool UpstreamConnected;
    public bool TileVisible
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            ResetPreviewSample();
            PreviewEligibilityChanged?.Invoke(this);
        }
    } = true;
    public byte[]? FrameBgra;
    public byte[]? PaintedFrameBgra;
    public int FrameW;
    public int FrameH;
    public long FrameSeq; // Generation of the latest decoded frame.
    public long LastPaintedFrameSeq { get; private set; }
    public long PaintedFrameCount { get; private set; }
    public string FrameMode
    {
        get;
        set
        {
            if (field != value)
                ResetPreviewSample();
            field = value;
        }
    } = "none";
    public string PreviewNote = "waiting for scrcpy";
    public double? MeasuredFps { get; private set; }
    private string? _sampleMode;
    private long _sampleAt;
    private long _samplePaintedCount;

    public string ActivePreview => !Connected || !TileVisible ? "none" :
        !IsAndroid && Thumb != 0 ? "thumbnail" : HasFrame && UsesFrameStream ? FrameMode : "none";
    public string PreviewReason => !Connected ? "disconnected" : !TileVisible ? "hidden" :
        UsesFrameStream ? PreviewNote : Hwnd != 0 ? "DWM thumbnail unavailable" : "waiting for window";
    public string PreviewText => ActivePreview switch
    {
        "thumbnail" => "DWM",
        "scrcpy" => MeasuredFps is double fps ? $"scrcpy {fps:0.#} fps" : "scrcpy",
        _ => "no preview",
    };

    // Called under the monitor lock with the generation captured when painting began.
    public void RecordPaintedFrame(long sequence)
    {
        if (sequence <= LastPaintedFrameSeq)
            return;
        LastPaintedFrameSeq = sequence;
        PaintedFrameCount++;
    }

    // A transition can begin and end between samples. Keep the lifetime paint counters intact.
    private void ResetPreviewSample()
    {
        _sampleMode = null;
        MeasuredFps = null;
    }

    // Only scrcpy frames pass through the manager's paint path.
    public JsonObject SamplePreview(long now)
    {
        long elapsed = now - _sampleAt;
        string mode = ActivePreview;
        if (mode != _sampleMode || elapsed >= 500)
        {
            MeasuredFps = mode == _sampleMode && mode == "scrcpy"
                ? Math.Round(1000.0 * (PaintedFrameCount - _samplePaintedCount) / elapsed, 1)
                : null;
            _sampleMode = mode;
            _sampleAt = now;
            _samplePaintedCount = PaintedFrameCount;
        }
        return new JsonObject
        {
            ["pid"] = Pid, ["mode"] = mode,
            ["fps"] = MeasuredFps,
            ["reason"] = mode == "none" ? PreviewReason : null,
        };
    }

    public KillJob? Job;
    public string JobNote = "";

    public bool HasFrame => FrameBgra is { Length: > 0 } && FrameW > 0 && FrameH > 0;
    public bool UsesFrameStream => IsAndroid || (Hwnd == 0 && string.Equals(PreviewMode, "frame", StringComparison.OrdinalIgnoreCase));

    // UI thread only
    public nint Thumb;
    public nint ThumbSource;
    public Size Source;
    public Rectangle Tile, Caption, Body;
    // Where the picture is, inside Body (empty without one).
    public Rectangle Dest;

    // The tile's name: the label the game was started with, else its instance.
    public string Title => Endpoint.Label.Length > 0 ? Endpoint.Label : Endpoint.Instance.Length > 0 ? Endpoint.Instance : "Minecraft";

    // What follows the title: the instance (when the title is the label) and the pid.
    public string Subtitle =>
        (Endpoint.Label.Length > 0 && Endpoint.Instance.Length > 0 ? Endpoint.Instance + "  ·  " : "") +
        "pid " + Pid.ToString(CultureInfo.InvariantCulture);

    // The WebSocket url with the token, ready for a test script.
    public string UrlWithToken =>
        Endpoint.Token.Length == 0 ? Endpoint.Url : Endpoint.Url + (Endpoint.Url.Contains('?') ? "&" : "?") + "token=" + Endpoint.Token;

    // Takes the window fields of a ping or state reply (hwnd, client {w,h}) and the input counter.
    public void Apply(JsonObject reply, DateTime now)
    {
        bool wasFrameStream = UsesFrameStream;
        bool wasAndroid = IsAndroid;
        string oldSerial = Serial;
        if (reply["hwnd"] is JsonValue h && h.TryGetValue(out long hwnd))
            Hwnd = (nint)hwnd;
        if (reply["platform"] is JsonValue plat && plat.TryGetValue(out string? p) &&
            string.Equals(p, "android", StringComparison.OrdinalIgnoreCase))
            IsAndroid = true;
        if (reply["serial"] is JsonValue device && device.TryGetValue(out string? serial) && !string.IsNullOrWhiteSpace(serial))
            Serial = serial.Trim();
        if (reply["androidMode"] is JsonValue am && am.TryGetValue(out string? mode) && !string.IsNullOrWhiteSpace(mode))
            AndroidMode = mode.Trim();
        if (reply["previewMode"] is JsonValue pm && pm.TryGetValue(out string? pmode) && !string.IsNullOrWhiteSpace(pmode))
            PreviewMode = pmode.Trim();
        if (wasFrameStream != UsesFrameStream)
            ResetPreviewSample();
        if (reply["bridgeMode"] is JsonValue bm && bm.TryGetValue(out string? bmode) && !string.IsNullOrWhiteSpace(bmode))
            BridgeMode = bmode.Trim();
        if (reply["upstreamConnected"] is JsonValue uc && uc.TryGetValue(out bool upstreamConnected))
            UpstreamConnected = upstreamConnected;
        if (reply["client"] is JsonObject c)
        {
            int cw = 0, ch = 0;
            bool hasW = (c["w"] is JsonValue w && w.TryGetValue(out cw)) ||
                        (c["width"] is JsonValue w2 && w2.TryGetValue(out cw));
            bool hasH = (c["h"] is JsonValue hh && hh.TryGetValue(out ch)) ||
                        (c["height"] is JsonValue h2 && h2.TryGetValue(out ch));
            if (hasW && hasH && cw > 0 && ch > 0)
                ClientSize = new Size(cw, ch);
        }
        if (reply["audio"] is JsonValue a && a.TryGetValue(out bool audio))
            Audio = audio;
        if (reply["grabbed"] is JsonValue gr && gr.TryGetValue(out bool grabbed))
            Grabbed = grabbed;
        if (reply["clients"] is JsonValue n && n.TryGetValue(out int clients))
            Clients = clients;
        if (reply["stats"] is JsonObject stats && stats["synthetic"] is JsonValue s && s.TryGetValue(out long synthetic))
        {
            if (Synthetic >= 0 && synthetic != Synthetic)
                LastInput = now;
            Synthetic = synthetic;
        }
        if (wasAndroid != IsAndroid || oldSerial != Serial)
            PreviewEligibilityChanged?.Invoke(this);
    }

    // The status line on the tile's right and the colour of its dot.
    public (string Text, GameStatusKind Kind) Status(DateTime now)
    {
        if (Closing)
            return ("closing", GameStatusKind.Bad);
        if (!Connected)
            return ("connecting", GameStatusKind.Idle);
        if (!Attached && AttachNote.Length > 0)
            return ("not attached", GameStatusKind.Bad);
        if (Failures >= 3)
            return ("not answering", GameStatusKind.Bad);
        bool ready = Hwnd != 0 || (UsesFrameStream && ((ClientSize.Width > 0 && ClientSize.Height > 0) || HasFrame));
        if (!ready)
            return ("starting", GameStatusKind.Idle);
        if (Controlled)
            return (Extras("controlled"), GameStatusKind.Active);
        if (LastInput != DateTime.MinValue && (now - LastInput).TotalSeconds < 5)
            return (Extras("input"), GameStatusKind.Active);
        string text = "idle " + Ago(now - (LastInput != DateTime.MinValue ? LastInput : Started));
        if (Clients > 1)
            text += "  ·  " + (Clients - 1).ToString(CultureInfo.InvariantCulture) + (Clients == 2 ? " client" : " clients");
        return (Extras(text), GameStatusKind.Idle);
    }

    private string Extras(string status) => Audio ? status + "  ·  sound on" : status;

    // Effective logical game dimensions, swapping width/height if a frame stream rotated relative to ClientSize/Source.
    private Size EffectiveGameSize()
    {
        var size = ClientSize.Width > 0 && ClientSize.Height > 0 ? ClientSize : Source;
        if (size.Width <= 0 || size.Height <= 0)
            return Size.Empty;
        if (UsesFrameStream && HasFrame && FrameW != FrameH && size.Width != size.Height &&
            (FrameW > FrameH) != (size.Width > size.Height))
        {
            return new Size(size.Height, size.Width);
        }
        return size;
    }

    private Point MapToGamePixels(Point p, Size size)
    {
        int gx = Math.Clamp((int)((long)(p.X - Dest.Left) * size.Width / Dest.Width), 0, size.Width - 1);
        int gy = Math.Clamp((int)((long)(p.Y - Dest.Top) * size.Height / Dest.Height), 0, size.Height - 1);
        return new Point(gx, gy);
    }

    // A point of the picture (window client coordinates) in game client pixels; null outside it.
    public Point? ToGame(Point p)
    {
        if (Dest.Width <= 0 || Dest.Height <= 0 || !Dest.Contains(p))
            return null;
        var size = EffectiveGameSize();
        return size.IsEmpty ? null : MapToGamePixels(p, size);
    }

    // Maps a window client coordinate to game client pixels, clamping to Dest edges (e.g. drags released at the edge).
    public Point? ToGameClamped(Point p)
    {
        if (Dest.Width <= 0 || Dest.Height <= 0)
            return null;
        var size = EffectiveGameSize();
        if (size.IsEmpty)
            return null;
        var clamped = new Point(
            Math.Clamp(p.X, Dest.Left, Dest.Right - 1),
            Math.Clamp(p.Y, Dest.Top, Dest.Bottom - 1));
        return MapToGamePixels(clamped, size);
    }

    public static string Ago(TimeSpan d)
    {
        if (d < TimeSpan.Zero)
            d = TimeSpan.Zero;
        if (d.TotalSeconds < 60)
            return ((int)d.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s";
        if (d.TotalMinutes < 60)
            return ((int)d.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " min";
        return ((int)d.TotalHours).ToString(CultureInfo.InvariantCulture) + " h " + d.Minutes.ToString(CultureInfo.InvariantCulture) + " min";
    }
}
