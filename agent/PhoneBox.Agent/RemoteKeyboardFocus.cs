using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

public sealed record FocusState(string Target, bool Editable, bool Password);

/// <summary>
/// Tracks Windows UI Automation focus on an MTA background thread while remote keyboard clients are active.
/// Uses lightweight COM IUIAutomation (UIAutomationCore.dll) directly so PhoneBox needs no WPF dependency.
/// Never reads text contents or passwords — only reports whether an editable field is focused.
/// </summary>
public sealed class RemoteKeyboardFocus : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<Action<FocusState>> _listeners = [];
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private long _revision;
    private nint _lastHwnd;
    private FocusState _current = new("0", false, false);

    public FocusState Current { get { lock (_lock) return _current; } }

    public IDisposable Subscribe(Action<FocusState> onFocus)
    {
        FocusState initial;
        lock (_lock)
        {
            _listeners.Add(onFocus);
            initial = _current;
            EnsureRunningLocked();
        }
        try { onFocus(initial); } catch { }
        return new Subscription(this, onFocus);
    }

    public bool Accepts(string? target)
    {
#if WINDOWS
        if (IsModifierDown()) return false;
        lock (_lock)
        {
            if (string.IsNullOrEmpty(target)) return true;
            if (!string.Equals(target, _current.Target, StringComparison.Ordinal)) return false;
            return _lastHwnd == 0 || GetForegroundWindow() == _lastHwnd;
        }
#else
        return true;
#endif
    }

    public static bool IsModifierDown()
    {
#if WINDOWS
        return (GetAsyncKeyState(0x10 /* SHIFT */) & 0x8000) != 0
            || (GetAsyncKeyState(0x11 /* CONTROL */) & 0x8000) != 0
            || (GetAsyncKeyState(0x12 /* MENU */) & 0x8000) != 0
            || (GetAsyncKeyState(0x5B /* LWIN */) & 0x8000) != 0
            || (GetAsyncKeyState(0x5C /* RWIN */) & 0x8000) != 0;
#else
        return false;
#endif
    }

    public static nint ForegroundWindow()
    {
#if WINDOWS
        return GetForegroundWindow();
#else
        return 0;
#endif
    }

    private void EnsureRunningLocked()
    {
#if WINDOWS
        if (_thread is not null) return;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var thread = new Thread(() => PollLoop(cts.Token))
        {
            IsBackground = true,
            Name = "PhoneBox.UiaFocus",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        _thread = thread;
        thread.Start();
#endif
    }

    private void Unsubscribe(Action<FocusState> listener)
    {
        CancellationTokenSource? toCancel = null;
        lock (_lock)
        {
            _listeners.Remove(listener);
            if (_listeners.Count == 0 && _cts is not null)
            {
                toCancel = _cts;
                _cts = null;
                _thread = null;
            }
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); toCancel.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? toCancel;
        lock (_lock)
        {
            _listeners.Clear();
            toCancel = _cts;
            _cts = null;
            _thread = null;
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); toCancel.Dispose(); } catch { }
        }
    }

    private sealed class Subscription(RemoteKeyboardFocus owner, Action<FocusState> listener) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Unsubscribe(listener);
        }
    }

#if WINDOWS
    private void PollLoop(CancellationToken ct)
    {
        IUIAutomation? uia = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"));
            if (type is not null) uia = Activator.CreateInstance(type) as IUIAutomation;
        }
        catch { }

        var lastEditable = false;
        var lastPassword = false;
        nint lastHwnd = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var hwnd = GetForegroundWindow();
                var editable = false;
                var password = false;

                if (uia is not null && hwnd != 0)
                {
                    IUIAutomationElement? focused = null;
                    try
                    {
                        focused = uia.GetFocusedElement();
                        if (focused is not null)
                        {
                            password = focused.CurrentIsPassword != 0;
                            var ctrlType = focused.CurrentControlType;
                            var isEnabled = focused.CurrentIsEnabled != 0;
                            if (isEnabled && (ctrlType == 50004 /* Edit */ || ctrlType == 50030 /* Document */ || password))
                            {
                                editable = true;
                            }
                            else if (isEnabled)
                            {
                                // Check if ValuePattern (10002) is available and not read-only
                                var valPat = focused.GetCurrentPattern(10002);
                                if (valPat is IUIAutomationValuePattern vp)
                                {
                                    editable = vp.CurrentIsReadOnly == 0;
                                    Marshal.ReleaseComObject(valPat);
                                }
                                else if (valPat is not null)
                                {
                                    Marshal.ReleaseComObject(valPat);
                                }
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        if (focused is not null) Marshal.ReleaseComObject(focused);
                    }
                }

                if (hwnd != lastHwnd || editable != lastEditable || password != lastPassword)
                {
                    lastHwnd = hwnd;
                    lastEditable = editable;
                    lastPassword = password;
                    FocusState next;
                    Action<FocusState>[] targets;
                    lock (_lock)
                    {
                        _revision++;
                        _lastHwnd = hwnd;
                        next = new FocusState(_revision.ToString(), editable, password);
                        _current = next;
                        targets = [.. _listeners];
                    }
                    foreach (var fn in targets)
                    {
                        try { fn(next); } catch { }
                    }
                }
            }
            catch { }

            ct.WaitHandle.WaitOne(250);
        }

        if (uia is not null)
        {
            try { Marshal.ReleaseComObject(uia); } catch { }
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    // Minimal COM IUIAutomation vtable declarations (UIAutomationCore.dll, Windows 7+)
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void _v0(); void _v1(); void _v2(); void _v3(); void _v4();
        IUIAutomationElement? GetFocusedElement();
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void _v0(); void _v1(); void _v2(); void _v3(); void _v4(); void _v5(); void _v6();
        [return: MarshalAs(UnmanagedType.IUnknown)] object? GetCurrentPattern(int patternId);
        void _v8(); void _v9(); void _v10(); void _v11(); void _v12(); void _v13();
        void _v14(); void _v15(); void _v16(); void _v17();
        int CurrentControlType { get; }
        void _v19(); void _v20(); void _v21(); void _v22(); void _v23(); void _v24();
        void _v25(); void _v26(); void _v27(); void _v28();
        int CurrentIsEnabled { get; }
        void _v30(); void _v31();
        int CurrentIsPassword { get; }
    }

    [ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationValuePattern
    {
        void SetValue([MarshalAs(UnmanagedType.BStr)] string val);
        string CurrentValue { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentIsReadOnly { get; }
    }
#endif
}
