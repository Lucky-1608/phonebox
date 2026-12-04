#if WINDOWS
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// Read-only Windows HDR detection (DisplayConfig API) to warn when HDR may override monitor brightness sliders.
/// </summary>
internal static class DisplayColor
{
    private const uint ActivePaths = 2;
    private const int InsufficientBuffer = 122;

    internal static bool? IsHdrActive()
    {
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (GetDisplayConfigBufferSizes(ActivePaths, out var pathCount, out var modeCount) != 0) return null;
                if (pathCount > 1024 || modeCount > 4096) return null;
                var paths = new DisplayPath[pathCount];
                var modes = new DisplayMode[modeCount];
                var error = QueryDisplayConfig(ActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (error == InsufficientBuffer) continue;
                if (error != 0) return null;
                var values = new List<bool?>();
                for (var i = 0; i < pathCount; i++)
                    if (paths[i].Target.Available != 0) values.Add(ReadTarget(paths[i].Target));
                return Combine(values);
            }
        }
        catch { }
        return null;
    }

    private static bool? ReadTarget(PathTarget target)
    {
        var modern = new AdvancedColorInfo2 { Header = Header(15, 36, target) };
        if (GetAdvancedColorInfo2(ref modern) == 0) return modern.ActiveColorMode switch { 0 or 1 => false, 2 => true, _ => null };
        var legacy = new AdvancedColorInfo { Header = Header(9, 32, target) };
        return GetAdvancedColorInfo(ref legacy) == 0 ? ((legacy.Flags & 2) != 0 && (legacy.Flags & 4) == 0) : null;
    }

    private static bool? Combine(IEnumerable<bool?> states)
    {
        var any = false;
        var unknown = false;
        foreach (var state in states)
        {
            if (state == true) return true;
            any = true;
            unknown |= state is null;
        }
        return any && !unknown ? false : null;
    }

    private static DeviceHeader Header(uint type, uint size, PathTarget target) =>
        new() { Type = type, Size = size, Adapter = target.Adapter, Id = target.Id };

    [StructLayout(LayoutKind.Sequential)] private struct Luid { internal uint Low; internal int High; }
    [StructLayout(LayoutKind.Sequential)] private struct PathSource { internal Luid Adapter; internal uint Id, ModeIndex, Status; }
    [StructLayout(LayoutKind.Sequential)] private struct PathTarget
    {
        internal Luid Adapter;
        internal uint Id, ModeIndex, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, Scanline;
        internal int Available;
        internal uint Status;
    }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayPath { internal PathSource Source; internal PathTarget Target; internal uint Flags; }
    [StructLayout(LayoutKind.Explicit, Size = 64)] private struct DisplayMode { }
    [StructLayout(LayoutKind.Sequential)] private struct DeviceHeader { internal uint Type, Size; internal Luid Adapter; internal uint Id; }
    [StructLayout(LayoutKind.Sequential)] private struct AdvancedColorInfo { internal DeviceHeader Header; internal uint Flags, Encoding, Bits; }
    [StructLayout(LayoutKind.Sequential)] private struct AdvancedColorInfo2 { internal DeviceHeader Header; internal uint Flags, Encoding, Bits, ActiveColorMode; }

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths, ref uint modeCount, [Out] DisplayMode[] modes, IntPtr topology);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetAdvancedColorInfo(ref AdvancedColorInfo info);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetAdvancedColorInfo2(ref AdvancedColorInfo2 info);
}
#endif
