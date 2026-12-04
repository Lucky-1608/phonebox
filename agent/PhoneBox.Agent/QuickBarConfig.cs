namespace PhoneBox.Agent;

/// <summary>
/// Settings for the swipe-down Quick Controls sliding bar and companion features
/// (Touch & Sign, Screen Capture/Recording, PC Apps, Clipboard History, File Transfer).
/// Folder paths stay on this computer and are never sent to the phone.
/// </summary>
public sealed class QuickBarConfig
{
    public bool Enabled { get; set; } = true;
    public bool AllowInput { get; set; } = true;
    public bool AllowCapture { get; set; } = true;
    public bool AllowApps { get; set; } = true;
    public bool AllowFiles { get; set; } = true;
    public bool AllowClipboardHistory { get; set; } = true;
    /// <summary>auto | on | off — disables blur/heavy animations on low-RAM Android devices.</summary>
    public string PerformanceMode { get; set; } = "auto";
    /// <summary>Optional folder override for screenshots & recordings (defaults to Pictures\PhoneBox & Videos\PhoneBox).</summary>
    public string? CaptureFolder { get; set; }
    /// <summary>Optional folder override for incoming phone-to-PC file transfers (defaults to Downloads\PhoneBox).</summary>
    public string? TransferFolder { get; set; }
}
