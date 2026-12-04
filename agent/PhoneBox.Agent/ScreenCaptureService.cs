using System.Diagnostics;
#if WINDOWS
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Forms;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
#endif

namespace PhoneBox.Agent;

public sealed record CaptureSavedInfo(string Kind, string Path, string Name, int Width, int Height, long? DurationMs = null);

public sealed record CaptureStatus(
    bool Supported,
    bool Allowed,
    bool Recording,
    long? StartedAt,
    int? Width,
    int? Height,
    int? Fps,
    CaptureSavedInfo? LastSaved);

/// <summary>
/// Per-Monitor DPI-aware PNG screenshots and hardware-accelerated WinRT H.264 MP4 screen recording.
/// Recordings run in-process and finalize cleanly on StopAsync() or agent shutdown.
/// </summary>
public sealed class ScreenCaptureService(ConfigStore config, StateSignal signal, ILogger<ScreenCaptureService> log) : IDisposable
{
    private const int RecordFps = 15;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();

    private bool _recording;
    private long? _startedAt;
    private int? _width;
    private int? _height;
    private CaptureSavedInfo? _lastSaved;
    private int _stopping;
    private Task<CaptureSavedInfo?>? _recordTask;

    public CaptureStatus Status()
    {
        var cfg = config.Get();
        var allowed = cfg.QuickBar.Enabled && cfg.QuickBar.AllowCapture;
        lock (_stateLock)
        {
            return new CaptureStatus(
                Supported: OperatingSystem.IsWindows(),
                Allowed: allowed,
                Recording: _recording,
                StartedAt: _startedAt,
                Width: _width,
                Height: _height,
                Fps: _recording ? RecordFps : null,
                LastSaved: _lastSaved);
        }
    }

    public async Task<(CaptureSavedInfo? Saved, string? Error)> TakeScreenshotAsync(CancellationToken ct)
    {
        var cfg = config.Get();
        if (!cfg.QuickBar.Enabled || !cfg.QuickBar.AllowCapture)
            return (null, "Screen capture is disabled in settings");
#if WINDOWS
        await _gate.WaitAsync(ct);
        try
        {
            var bounds = MainScreen();
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(bitmap))
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);

            var path = Destination(cfg.QuickBar.CaptureFolder, video: false);
            using (var file = new FileStream(path, FileMode.CreateNew))
                bitmap.Save(file, ImageFormat.Png);

            var saved = new CaptureSavedInfo("screenshot", path, Path.GetFileName(path), bounds.Width, bounds.Height);
            lock (_stateLock) _lastSaved = saved;
            signal.Pulse();
            log.LogInformation("Screenshot saved to {Name}", saved.Name);
            return (saved, null);
        }
        catch (Exception ex)
        {
            log.LogWarning("Screenshot failed: {Msg}", ex.Message);
            return (null, "Could not capture screenshot");
        }
        finally { _gate.Release(); }
#else
        await Task.CompletedTask;
        return (null, "Screen capture requires Windows");
#endif
    }

    public async Task<(CaptureStatus Status, string? Error)> StartRecordingAsync(CancellationToken ct)
    {
        var cfg = config.Get();
        if (!cfg.QuickBar.Enabled || !cfg.QuickBar.AllowCapture)
            return (Status(), "Screen capture is disabled in settings");
#if WINDOWS
        await _gate.WaitAsync(ct);
        try
        {
            lock (_stateLock)
            {
                if (_recording) return (Status(), "A recording is already running");
            }

            var bounds = MainScreen();
            var scale = Math.Min(1d, Math.Min(1920d / bounds.Width, 1080d / bounds.Height));
            var width = Math.Max(2, (int)(bounds.Width * scale) / 2 * 2);
            var height = Math.Max(2, (int)(bounds.Height * scale) / 2 * 2);
            var path = Destination(cfg.QuickBar.CaptureFolder, video: true);

            Volatile.Write(ref _stopping, 0);
            var startedTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            _recordTask = Task.Run(async () =>
            {
                try
                {
                    return await RecordLoopAsync(bounds, width, height, path, startedTcs);
                }
                catch (Exception ex)
                {
                    startedTcs.TrySetResult(ex.Message);
                    log.LogWarning("Screen recording error: {Msg}", ex.Message);
                    return null;
                }
            }, CancellationToken.None);

            var startErr = await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (startErr is not null)
                return (Status(), startErr);

            signal.Pulse();
            return (Status(), null);
        }
        catch (Exception ex)
        {
            log.LogWarning("Start recording failed: {Msg}", ex.Message);
            return (Status(), "Could not start recording");
        }
        finally { _gate.Release(); }
#else
        await Task.CompletedTask;
        return (Status(), "Screen recording requires Windows");
#endif
    }

    public async Task<(CaptureSavedInfo? Saved, string? Error)> StopRecordingAsync(CancellationToken ct)
    {
#if WINDOWS
        Task<CaptureSavedInfo?>? active;
        lock (_stateLock)
        {
            if (!_recording || _recordTask is null)
                return (null, "No recording is currently running");
            active = _recordTask;
        }
        Volatile.Write(ref _stopping, 1);
        try
        {
            var saved = await active.WaitAsync(TimeSpan.FromSeconds(15), ct);
            signal.Pulse();
            return saved is not null ? (saved, null) : (null, "Recording stopped without saving");
        }
        catch (Exception ex)
        {
            log.LogWarning("Stop recording failed: {Msg}", ex.Message);
            return (null, "Could not finalize recording");
        }
#else
        await Task.CompletedTask;
        return (null, "Screen recording requires Windows");
#endif
    }

    public void Dispose()
    {
        Volatile.Write(ref _stopping, 1);
        try { _recordTask?.Wait(TimeSpan.FromSeconds(5)); } catch { }
        _gate.Dispose();
    }

#if WINDOWS
    private async Task<CaptureSavedInfo?> RecordLoopAsync(Rectangle bounds, int width, int height, string path, TaskCompletionSource<string?> startedTcs)
    {
        using var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var frameGraphics = Graphics.FromImage(frame);

        var raw = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)width, (uint)height);
        raw.FrameRate.Numerator = RecordFps;
        raw.FrameRate.Denominator = 1;

        var source = new MediaStreamSource(new VideoStreamDescriptor(raw))
        {
            BufferTime = TimeSpan.Zero,
            CanSeek = false,
        };

        var clock = new Stopwatch();
        Exception? captureError = null;
        var nextFrame = TimeSpan.Zero;
        var frameTime = TimeSpan.FromSeconds(1d / RecordFps);

        source.Starting += (_, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += (_, e) =>
        {
            try
            {
                if (Volatile.Read(ref _stopping) != 0 || clock.Elapsed.TotalMinutes >= 60) return;
                if (!clock.IsRunning) clock.Start();
                var delay = nextFrame - clock.Elapsed;
                if (delay > TimeSpan.Zero) Thread.Sleep(delay);
                if (Volatile.Read(ref _stopping) != 0) return;

                var timestamp = clock.Elapsed;
                nextFrame = timestamp + frameTime;
                CopyFrame(frameGraphics, bounds, width, height);

                var data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var bytes = new byte[width * height * 4];
                try { Marshal.Copy(data.Scan0, bytes, 0, bytes.Length); }
                finally { frame.UnlockBits(data); }

                var sample = MediaStreamSample.CreateFromBuffer(bytes.AsBuffer(), timestamp);
                sample.Duration = frameTime;
                e.Request.Sample = sample;
            }
            catch (Exception ex)
            {
                captureError = ex;
                Volatile.Write(ref _stopping, 1);
            }
        };

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Audio = null;
        profile.Video.Width = (uint)width;
        profile.Video.Height = (uint)height;
        profile.Video.FrameRate.Numerator = RecordFps;
        profile.Video.FrameRate.Denominator = 1;
        profile.Video.Bitrate = 6_000_000;

        try
        {
            using (File.Create(path)) { }
            var file = await StorageFile.GetFileFromPathAsync(path);
            using (var output = await file.OpenAsync(FileAccessMode.ReadWrite))
            {
                var encoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
                var prepared = await encoder.PrepareMediaStreamSourceTranscodeAsync(source, output, profile);
                if (!prepared.CanTranscode)
                    throw new InvalidOperationException($"Windows video encoder unavailable: {prepared.FailureReason}");

                var encoding = prepared.TranscodeAsync().AsTask();
                lock (_stateLock)
                {
                    _recording = true;
                    _startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _width = width;
                    _height = height;
                }
                startedTcs.TrySetResult(null);

                await encoding;
                if (captureError is not null) throw captureError;
                await output.FlushAsync();
            }

            var saved = new CaptureSavedInfo("recording", path, Path.GetFileName(path), width, height, clock.ElapsedMilliseconds);
            lock (_stateLock)
            {
                _recording = false;
                _startedAt = null;
                _width = null;
                _height = null;
                _lastSaved = saved;
            }
            signal.Pulse();
            log.LogInformation("Screen recording saved to {Name} ({Ms} ms)", saved.Name, saved.DurationMs);
            return saved;
        }
        catch
        {
            lock (_stateLock)
            {
                _recording = false;
                _startedAt = null;
                _width = null;
                _height = null;
            }
            try { File.Delete(path); } catch { }
            throw;
        }
    }

    private static Rectangle MainScreen()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        return Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("No primary monitor available");
    }

    private static string Destination(string? customRoot, bool video)
    {
        string folder;
        if (!string.IsNullOrWhiteSpace(customRoot) && Path.IsPathFullyQualified(customRoot))
        {
            folder = Path.Combine(customRoot, video ? "Recordings" : "Screenshots");
        }
        else
        {
            var root = Environment.GetFolderPath(video ? Environment.SpecialFolder.MyVideos : Environment.SpecialFolder.MyPictures);
            folder = Path.Combine(root, "PhoneBox", video ? "Recordings" : "Screenshots");
        }
        Directory.CreateDirectory(folder);
        var prefix = video ? "Recording" : "Screenshot";
        var ext = video ? "mp4" : "png";
        return Path.Combine(folder, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}.{ext}");
    }

    private static void CopyFrame(Graphics graphics, Rectangle bounds, int width, int height)
    {
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var target = graphics.GetHdc();
            try
            {
                SetStretchBltMode(target, 4 /* HALFTONE */);
                if (!StretchBlt(target, 0, 0, width, height, screen, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x00CC0020))
                    throw new Win32Exception();
            }
            finally { graphics.ReleaseHdc(target); }
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool StretchBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sx, int sy, int sw, int sh, uint operation);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
#endif
}
