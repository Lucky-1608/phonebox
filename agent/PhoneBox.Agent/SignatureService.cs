using System.Text.Json;
#if WINDOWS
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
#endif

namespace PhoneBox.Agent;

public sealed record SignatureRequest(string? Color, double[][][]? Strokes);

public sealed record SignatureResult(bool Ok, string? Path, string? Name, int Width, int Height, bool Clipboard, bool PasteRequested, string? Error = null);

/// <summary>
/// Renders finger/stylus signature strokes into a transparent 1600x600 PNG in Pictures\PhoneBox\Signatures
/// and optionally copies PNG+Bitmap to the Windows clipboard and pastes (Ctrl+V) into the active PC app.
/// </summary>
public sealed class SignatureService(ConfigStore config, ILogger<SignatureService> log)
{
    internal const int CanvasWidth = 1600;
    internal const int CanvasHeight = 600;
    internal const int MaxStrokes = 64;
    internal const int MaxPoints = 2048;

    public static string? Validate(SignatureRequest? req)
    {
        if (req is null) return "Missing signature payload";
        var color = (req.Color ?? "black").Trim().ToLowerInvariant();
        if (color is not ("black" or "blue")) return "Ink color must be black or blue";
        if (req.Strokes is not { Length: >= 1 and <= MaxStrokes }) return $"Provide 1 to {MaxStrokes} strokes";
        var total = 0;
        foreach (var stroke in req.Strokes)
        {
            if (stroke is not { Length: >= 1 }) return "Empty stroke";
            total += stroke.Length;
            if (total > MaxPoints) return $"Signature exceeds {MaxPoints} points";
            foreach (var pt in stroke)
            {
                if (pt is not { Length: >= 2 }) return "Invalid stroke point";
                if (!double.IsFinite(pt[0]) || !double.IsFinite(pt[1])) return "Non-finite point";
                if (pt[0] < 0 || pt[0] > 1 || pt[1] < 0 || pt[1] > 1) return "Stroke point out of 0..1 range";
            }
        }
        return null;
    }

    public SignatureResult SaveOrInsert(SignatureRequest? req, bool insert)
    {
        var cfg = config.Get();
        if (!cfg.QuickBar.Enabled || !cfg.QuickBar.AllowInput)
            return new(false, null, null, CanvasWidth, CanvasHeight, false, false, "Touch & Sign is disabled in settings");

        if (Validate(req) is { } err)
            return new(false, null, null, CanvasWidth, CanvasHeight, false, false, err);

#if WINDOWS
        try
        {
            var fgBefore = insert ? RemoteKeyboardFocus.ForegroundWindow() : 0;
            var png = RenderPng(req!);
            var folder = ResolveFolder(cfg.QuickBar.CaptureFolder);
            Directory.CreateDirectory(folder);
            var name = $"Signature-{DateTime.Now:yyyyMMdd-HHmmss}.png";
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, png);

            var copied = false;
            var pasted = false;
            if (insert)
            {
                copied = CopyPngToClipboard(png);
                if (copied && fgBefore != 0 && RemoteKeyboardFocus.ForegroundWindow() == fgBefore
                    && !RemoteKeyboardFocus.IsModifierDown())
                {
                    pasted = KeySender.SendCombo(["ctrl", "v"]);
                }
            }
            log.LogInformation("Signature saved to {Name} (insert={Insert}, pasted={Pasted})", name, insert, pasted);
            return new(true, path, name, CanvasWidth, CanvasHeight, copied, pasted);
        }
        catch (Exception ex)
        {
            log.LogWarning("Signature failed: {Msg}", ex.Message);
            return new(false, null, null, CanvasWidth, CanvasHeight, false, false, "Could not save signature");
        }
#else
        return new(false, null, null, CanvasWidth, CanvasHeight, false, false, "Signature pad requires Windows");
#endif
    }

#if WINDOWS
    private static string ResolveFolder(string? customRoot)
    {
        if (!string.IsNullOrWhiteSpace(customRoot) && Path.IsPathFullyQualified(customRoot))
            return Path.Combine(customRoot, "Signatures");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PhoneBox", "Signatures");
    }

    private static byte[] RenderPng(SignatureRequest req)
    {
        using var bitmap = new Bitmap(CanvasWidth, CanvasHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var ink = string.Equals(req.Color, "blue", StringComparison.OrdinalIgnoreCase)
            ? Color.FromArgb(255, 20, 62, 168)
            : Color.FromArgb(255, 18, 20, 24);

        using var pen = new Pen(ink, 5f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var dotBrush = new SolidBrush(ink);

        foreach (var stroke in req.Strokes!)
        {
            if (stroke.Length == 1)
            {
                var x = (float)(stroke[0][0] * CanvasWidth);
                var y = (float)(stroke[0][1] * CanvasHeight);
                g.FillEllipse(dotBrush, x - 2.5f, y - 2.5f, 5f, 5f);
                continue;
            }
            var pts = new PointF[stroke.Length];
            for (var i = 0; i < stroke.Length; i++)
                pts[i] = new PointF((float)(stroke[i][0] * CanvasWidth), (float)(stroke[i][1] * CanvasHeight));
            g.DrawLines(pen, pts);
        }

        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static bool CopyPngToClipboard(byte[] png)
    {
        var ok = false;
        var done = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            try
            {
                using var ms = new MemoryStream(png);
                using var bmp = new Bitmap(ms);
                var data = new System.Windows.Forms.DataObject();
                data.SetData("PNG", new MemoryStream(png));
                data.SetData(System.Windows.Forms.DataFormats.Bitmap, true, bmp);
                System.Windows.Forms.Clipboard.SetDataObject(data, true, 4, 75);
                ok = true;
            }
            catch { }
            finally { done.Set(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        done.Wait(2000);
        return ok;
    }
#endif
}
