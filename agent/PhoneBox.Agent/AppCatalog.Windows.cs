using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

public sealed record RunningAppInfo(string Id, int Pid, string Name, string Title, string? Aumid);

public sealed partial class AppCatalog
{
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.-]*_[A-Za-z0-9]+![A-Za-z0-9][A-Za-z0-9._-]*\z")]
    private static partial Regex AumidRegex();

    internal static bool IsValidAumid(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128 && AumidRegex().IsMatch(id);

    internal static string WindowsAppId(string target, string? args)
    {
        var norm = target.Trim().Replace('\\', '/').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(args)) return IdOf(norm);
        var argHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(args.Trim())))[..16];
        return IdOf($"{norm}#{argHash}");
    }

#if WINDOWS
    private sealed record WinAppMeta(string Source, string? Args, string? IconLocation, string? Aumid, string MatchKey);
    private Dictionary<string, WinAppMeta> _winMeta = [];
    private Dictionary<string, string> _matchKeyToId = [];

    private const string InventoryScript = """
        $ErrorActionPreference = 'SilentlyContinue'
        $shell = New-Object -ComObject WScript.Shell
        $roots = @(
          [Environment]::GetFolderPath('CommonStartMenu'),
          [Environment]::GetFolderPath('StartMenu')
        ) | Where-Object { $_ -and (Test-Path $_) }
        $items = New-Object System.Collections.Generic.List[object]
        foreach ($root in $roots) {
          Get-ChildItem -Path $root -Filter *.lnk -Recurse -File | ForEach-Object {
            try {
              $sc = $shell.CreateShortcut($_.FullName)
              $target = $sc.TargetPath
              if ($target -and $target.EndsWith('.exe', [System.StringComparison]::OrdinalIgnoreCase) -and (Test-Path $target)) {
                $name = [System.IO.Path]::GetFileNameWithoutExtension($_.Name)
                if ($name -and $name -notmatch '^(uninstall|remove|readme|help|license)') {
                  $items.Add([PSCustomObject]@{
                    name = $name
                    target = $target
                    args = $sc.Arguments
                    icon = $sc.IconLocation
                    source = 'startmenu'
                    aumid = $null
                  })
                }
              }
            } catch {}
          }
        }
        try {
          $appsFolder = (New-Object -ComObject Shell.Application).NameSpace('shell:AppsFolder')
          if ($appsFolder) {
            foreach ($item in $appsFolder.Items()) {
              try {
                $aumid = $item.ExtendedProperty('System.AppUserModel.ID')
                if ($aumid -and $aumid.Contains('!')) {
                  $items.Add([PSCustomObject]@{
                    name = $item.Name
                    target = ('shell:AppsFolder\' + $aumid)
                    args = ''
                    icon = ''
                    source = 'packaged'
                    aumid = $aumid
                  })
                }
              } catch {}
            }
          }
        } catch {}
        $items | ConvertTo-Json -Compress -Depth 3
        """;

    private void ScanWindows(Dictionary<string, AppEntry> found)
    {
        var meta = new Dictionary<string, WinAppMeta>(StringComparer.Ordinal);
        var matchKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var json = RunPowerShell(InventoryScript, 15_000);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                IEnumerable<JsonElement> elements = doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement.EnumerateArray()
                    : doc.RootElement.ValueKind == JsonValueKind.Object ? [doc.RootElement] : [];

                foreach (var el in elements)
                {
                    var name = el.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
                    var target = el.TryGetProperty("target", out var t) ? t.GetString()?.Trim() : null;
                    var args = el.TryGetProperty("args", out var a) ? a.GetString()?.Trim() : null;
                    var icon = el.TryGetProperty("icon", out var ic) ? ic.GetString()?.Trim() : null;
                    var source = el.TryGetProperty("source", out var s) ? s.GetString()?.Trim() ?? "startmenu" : "startmenu";
                    var aumid = el.TryGetProperty("aumid", out var au) ? au.GetString()?.Trim() : null;

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(target)) continue;
                    if (source == "packaged" && !IsValidAumid(aumid)) continue;

                    var id = WindowsAppId(target, args);
                    var entry = new AppEntry(id, name, target);
                    if (found.TryAdd(id, entry))
                    {
                        var key = source == "packaged" && !string.IsNullOrEmpty(aumid)
                            ? "aumid:" + aumid.ToLowerInvariant()
                            : "path:" + target.Replace('\\', '/').ToLowerInvariant();
                        meta[id] = new WinAppMeta(source, string.IsNullOrWhiteSpace(args) ? null : args,
                            string.IsNullOrWhiteSpace(icon) ? null : icon, aumid, key);
                        matchKeys.TryAdd(key, id);
                    }
                }
            }
            catch (Exception ex) { log.LogWarning("Windows app inventory parse failed: {Msg}", ex.Message); }
        }

        lock (_lock)
        {
            _winMeta = meta;
            _matchKeyToId = matchKeys;
        }
    }

    private byte[]? WindowsIcon(AppEntry app)
    {
        WinAppMeta? meta;
        lock (_lock) _winMeta.TryGetValue(app.Id, out meta);
        if (meta?.Source == "packaged" && !string.IsNullOrEmpty(meta.Aumid))
            return AppIconExtractor.ExtractPackaged(meta.Aumid);
        return AppIconExtractor.ExtractClassic(app.Path, meta?.IconLocation);
    }

    public IReadOnlyList<RunningAppInfo> RunningApps()
    {
        List();
        Dictionary<string, string> matchKeys;
        lock (_lock) matchKeys = _matchKeyToId;

        var results = new List<RunningAppInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.MainWindowHandle == IntPtr.Zero) continue;
                var title = proc.MainWindowTitle;
                if (string.IsNullOrWhiteSpace(title)) continue;

                var aumid = TryGetProcessAumid((uint)proc.Id);
                string? exePath = null;
                try { exePath = proc.MainModule?.FileName; } catch { }

                string? matchedId = null;
                if (!string.IsNullOrEmpty(aumid))
                    matchKeys.TryGetValue("aumid:" + aumid.ToLowerInvariant(), out matchedId);
                if (matchedId is null && !string.IsNullOrEmpty(exePath))
                    matchKeys.TryGetValue("path:" + exePath.Replace('\\', '/').ToLowerInvariant(), out matchedId);

                var id = matchedId ?? $"proc:{proc.ProcessName.ToLowerInvariant()}";
                if (!seen.Add($"{id}:{proc.Id}")) continue;

                results.Add(new RunningAppInfo(id, proc.Id, proc.ProcessName, title, aumid));
            }
            catch { }
            finally { proc.Dispose(); }
        }
        return results;
    }

    public string? OpenWindows(AppEntry app)
    {
        WinAppMeta? meta;
        lock (_lock) _winMeta.TryGetValue(app.Id, out meta);

        try
        {
            if (meta?.Source == "packaged" && IsValidAumid(meta.Aumid))
            {
                using var _ = Process.Start(new ProcessStartInfo
                {
                    FileName = @"shell:AppsFolder\" + meta.Aumid,
                    UseShellExecute = true,
                });
                log.LogInformation("packaged app {Name} opened from phone", app.Name);
                return null;
            }

            if (!File.Exists(app.Path)) return $"{app.Name} is no longer installed";
            var psi = new ProcessStartInfo
            {
                FileName = app.Path,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(app.Path) ?? AppPaths.NeutralCwd,
            };
            if (!string.IsNullOrWhiteSpace(meta?.Args)) psi.Arguments = meta.Args;
            using var __ = Process.Start(psi);
            log.LogInformation("app {Name} opened from phone", app.Name);
            return null;
        }
        catch (Exception ex)
        {
            log.LogWarning("could not open app {Name}: {Msg}", app.Name, ex.Message);
            return $"Could not open {app.Name}";
        }
    }

    public string? Focus(string id, int? pid = null)
    {
        if (!OpenAllowed()) return "App control is disabled in settings";

        if (Find(id) is { } app)
        {
            WinAppMeta? meta;
            lock (_lock) _winMeta.TryGetValue(app.Id, out meta);
            if (meta?.Source == "packaged" && IsValidAumid(meta.Aumid))
                return OpenWindows(app);
        }

        var targetPid = pid;
        if (targetPid is null)
            targetPid = RunningApps().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))?.Pid;

        if (targetPid is null)
            return Find(id) is { } fallback ? OpenWindows(fallback) : "App is not running";

        try
        {
            using var proc = Process.GetProcessById(targetPid.Value);
            var hwnd = proc.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return "Window is no longer available";
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /* SW_RESTORE */);

            var fg = GetForegroundWindow();
            var fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0u;
            var targetThread = GetWindowThreadProcessId(hwnd, out _);
            var attached = false;
            try
            {
                if (fgThread != 0 && targetThread != 0 && fgThread != targetThread)
                    attached = AttachThreadInput(fgThread, targetThread, true);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached) AttachThreadInput(fgThread, targetThread, false);
            }
            return null;
        }
        catch { return "Could not focus app"; }
    }

    public string? Close(string id, int? pid = null)
    {
        if (!OpenAllowed()) return "App control is disabled in settings";
        var targetPid = pid ?? RunningApps().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))?.Pid;
        if (targetPid is null) return "App is not running";
        try
        {
            using var proc = Process.GetProcessById(targetPid.Value);
            var hwnd = proc.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return "Window is no longer available";
            // Polite WM_CLOSE only — never Process.Kill()
            PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            return null;
        }
        catch { return "Could not close app"; }
    }

    /// <summary>
    /// Resolves a foreground window's real app name, unwrapping UWP ApplicationFrameHost windows
    /// via child CoreWindow PID or GetApplicationUserModelId.
    /// </summary>
    internal static string? ResolveForegroundAppName(nint hwnd)
    {
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var pid) == 0) return null;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            if (!string.Equals(p.ProcessName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                return p.ProcessName;

            uint childPid = 0;
            EnumChildWindows(hwnd, (child, _) =>
            {
                GetWindowThreadProcessId(child, out var cpid);
                if (cpid != 0 && cpid != pid)
                {
                    childPid = cpid;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (childPid != 0)
            {
                using var cp = Process.GetProcessById((int)childPid);
                return cp.ProcessName;
            }
            return p.ProcessName;
        }
        catch { return null; }
    }

    internal static string? TryGetProcessAumid(uint pid)
    {
        var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            uint len = 0;
            var rc = GetApplicationUserModelId(handle, ref len, null);
            if (rc != 122 /* ERROR_INSUFFICIENT_BUFFER */ || len == 0 || len > 512) return null;
            var sb = new StringBuilder((int)len);
            return GetApplicationUserModelId(handle, ref len, sb) == 0 ? sb.ToString() : null;
        }
        catch { return null; }
        finally { CloseHandle(handle); }
    }

    private static string? RunPowerShell(string script, int timeoutMs)
    {
        try
        {
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encoded);

            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return null; }
            return p.ExitCode == 0 ? stdout.Result : null;
        }
        catch { return null; }
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder? buffer);
#else
    public IReadOnlyList<RunningAppInfo> RunningApps() => [];
    public string? Focus(string id, int? pid = null) => Open(id);
    public string? Close(string id, int? pid = null) => "Closing apps by window is supported on Windows only";
#endif
}
