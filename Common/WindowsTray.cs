using System.Runtime.InteropServices;
using System.Text;

namespace ListenerSound.Common;

public sealed class WindowsTray : IDisposable
{
    public event Action? HotkeyPressed;
    public event Action? ExitRequested;

    private const int HotkeyId = 1;
    private const int TrayIconId = 1;
    private const uint TrayMsg = 0x8000 + 1; // WM_APP + 1
    private const uint ShutdownMsg = 0x8000 + 2;
    private const uint ShowMsg = 0x8000 + 3;
    private const uint TimerId = 1;
    private const uint CreateNewConsole = 0x00000010;
    private const uint StartfUseShowWindow = 0x00000001;
    private const short SwHide = 0;

    private static WndProcDelegate? _wndProcDelegate;
    private static ConsoleCtrlHandlerDelegate? _ctrlHandler;
    private static WindowsTray? _active;
    private static int _relaunching;

    private readonly string? _relaunchMode;
    private readonly bool _startHidden;
    private readonly object _hotkeyLock = new();
    private readonly object _pollLock = new();
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private Thread? _pumpThread;
    private Thread? _showSignalThread;
    private Thread? _pollThread;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _pollCts;
    private volatile bool _hidden;
    private bool _hotkeyActive;
    private volatile bool _disposed;
    private uint _pendingVk;
    private long _lastHotkeyTick;
    private long _lastHotkeyRetryTick;

    public bool IsConsoleVisible => !_hidden;

    public WindowsTray(string? triggerKey = null, string? relaunchMode = null, bool startHidden = false)
    {
        _relaunchMode = relaunchMode;
        _startHidden = startHidden;
        _hidden = startHidden;
        _pendingVk = VkFromKey(triggerKey);
        _hotkeyActive = _pendingVk != 0;
        if (!string.IsNullOrWhiteSpace(triggerKey) && _pendingVk == 0)
            LogFile.Append($"Tecla de disparo no reconocida: '{triggerKey}'. No se registrará hotkey global.");
        _wndProcDelegate ??= WndProc;
        _ctrlHandler ??= CtrlHandler;
        _active = this;
        if (!string.IsNullOrEmpty(relaunchMode))
        {
            try
            {
                _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\ListenerSound_Show_{relaunchMode}");
            }
            catch { }
        }
    }

    public static void HideConsoleWindow()
    {
        if (!OperatingSystem.IsWindows()) return;
        var cw = GetConsoleWindow();
        if (cw != IntPtr.Zero) ShowWindow(cw, SwHide);
    }

    public void Start()
    {
        if (_pumpThread != null) return;

        _pumpThread = new Thread(Pump)
        {
            IsBackground = true,
            Name = "ListenerSound-TrayPump"
        };
        if (OperatingSystem.IsWindows())
        {
            _pumpThread.SetApartmentState(ApartmentState.STA);
        }
        _pumpThread.Start();

        if (_ctrlHandler != null)
        {
            SetConsoleCtrlHandler(_ctrlHandler, true);
        }
    }

    // Cambia la tecla global. RegisterHotKey puede fallar si otra app ya ocupa la
    // tecla (o para F12); en ese caso el sondeo de GetAsyncKeyState sigue
    // detectando la tecla aun con la ventana minimizada/oculta.
    public void SetHotkey(string? triggerKey)
    {
        if (_disposed) return;
        try
        {
            var vk = VkFromKey(triggerKey);
            lock (_hotkeyLock)
            {
                _pendingVk = vk;
                _hotkeyActive = false;
                if (_hwnd != IntPtr.Zero)
                {
                    UnregisterHotKey(_hwnd, HotkeyId);
                    if (vk != 0)
                    {
                        _hotkeyActive = RegisterHotKey(_hwnd, HotkeyId, 0, vk);
                        if (!_hotkeyActive)
                            LogFile.Append("No se pudo reservar la tecla global (posible conflicto con otra aplicación). Se detectará igualmente mientras el programa esté abierto.");
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(triggerKey) && vk == 0)
                LogFile.Append($"Tecla de disparo no reconocida: '{triggerKey}'. No se registrará hotkey global.");
            StartPolling(vk);
        }
        catch { _hotkeyActive = false; }
    }

    private void Pump()
    {
        var className = "ListenerSound_TrayWnd";
        var hInstance = GetModuleHandle(null);

        var wc = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate!),
            hInstance = hInstance,
            lpszClassName = className
        };
        RegisterClass(ref wc);

        _hwnd = CreateWindowEx(0, className, "ListenerSound", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return;

        // Registrar hotkey si hay tecla asignada. Independientemente del resultado
        // de RegisterHotKey se inicia el sondeo de respaldo: así la tecla dispara
        // también cuando la ventana está minimizada/oculta o la tecla está ocupada.
        if (_pendingVk != 0)
        {
            if (_startHidden)
                ActivateHotkeyWithRetry(_pendingVk);
            else
                ActivateHotkey(_pendingVk);
            StartPolling(_pendingVk);
        }

        _hIcon = LoadAppIcon();
        AddTrayIcon();
        if (_startHidden)
        {
            var cw = GetConsoleWindow();
            if (cw != IntPtr.Zero) ShowWindow(cw, SwHide);
            ShowBalloon("ListenerSound sigue en segundo plano", "Doble clic en este icono para volver.");
        }
        SetTimer(_hwnd, new IntPtr(TimerId), 500, IntPtr.Zero);

        if (_showEvent != null)
        {
            _showSignalThread = new Thread(ShowSignalLoop)
            {
                IsBackground = true,
                Name = "ListenerSound-ShowSignal"
            };
            _showSignalThread.Start();
        }

        while (!_disposed)
        {
            if (!GetMessage(out var msg, IntPtr.Zero, 0, 0)) break;
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        Cleanup();
    }

    private void ShowSignalLoop()
    {
        while (!_disposed)
        {
            bool signaled;
            try { signaled = _showEvent!.WaitOne(200); }
            catch { return; }
            if (!signaled) continue;
            var hwnd = _hwnd;
            if (hwnd != IntPtr.Zero) PostMessage(hwnd, ShowMsg, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void ActivateHotkey(uint vk)
    {
        lock (_hotkeyLock)
        {
            if (_hwnd == IntPtr.Zero) return;
            _hotkeyActive = RegisterHotKey(_hwnd, HotkeyId, 0, vk);
            if (!_hotkeyActive)
                LogFile.Append("No se pudo reservar la tecla global (posible conflicto con otra aplicación). Se detectará igualmente mientras el programa esté abierto.");
        }
    }

    private void ActivateHotkeyWithRetry(uint vk)
    {
        if (_hwnd == IntPtr.Zero) return;
        // Al relanzarse en segundo plano el proceso anterior puede retener la tecla
        // unos milisegundos mientras termina; reintentar brevemente.
        for (var attempt = 0; attempt < 10 && !_disposed; attempt++)
        {
            lock (_hotkeyLock)
            {
                if (RegisterHotKey(_hwnd, HotkeyId, 0, vk))
                {
                    _hotkeyActive = true;
                    return;
                }
            }
            Thread.Sleep(100);
        }
        _hotkeyActive = false;
        LogFile.Append("No se pudo reservar la tecla global (posible conflicto con otra aplicación). Se detectará igualmente mientras el programa esté abierto.");
    }

    // Sondeo de respaldo con GetAsyncKeyState: detecta la tecla configurada aunque
    // RegisterHotKey no esté disponible o la ventana esté oculta en la bandeja.
    private void StartPolling(uint vk)
    {
        lock (_pollLock)
        {
            StopPollingCore();
            if (_disposed || vk == 0) return;

            var cts = new CancellationTokenSource();
            _pollCts = cts;
            _pollThread = new Thread(() => PollKeyLoop(vk, cts.Token))
            {
                IsBackground = true,
                Name = "ListenerSound-HotkeyPoll"
            };
            _pollThread.Start();
        }
    }

    private void StopPolling()
    {
        lock (_pollLock)
        {
            StopPollingCore();
        }
    }

    private void StopPollingCore()
    {
        try { _pollCts?.Cancel(); } catch { }
        var thread = _pollThread;
        if (thread != null && thread != Thread.CurrentThread)
        {
            try { thread.Join(300); } catch { }
        }
        try { _pollCts?.Dispose(); } catch { }
        _pollCts = null;
        _pollThread = null;
    }

    private void PollKeyLoop(uint vk, CancellationToken token)
    {
        try
        {
            var wasDown = IsKeyDown(vk);
            while (!_disposed && !token.IsCancellationRequested)
            {
                Thread.Sleep(15);
                if (_disposed || token.IsCancellationRequested) break;

                var down = IsKeyDown(vk);
                if (down && !wasDown)
                    TriggerHotkey();
                wasDown = down;
            }
        }
        catch { }
    }

    private static bool IsKeyDown(uint vk) => (GetAsyncKeyState((int)vk) & 0x8000) != 0;

    // WM_HOTKEY y el sondeo pueden coincidir en la misma pulsación: se atiende
    // solo el primero dentro de una ventana breve para no duplicar disparos.
    private void TriggerHotkey()
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastHotkeyTick);
        if (last != 0 && now - last < 200) return;
        if (Interlocked.CompareExchange(ref _lastHotkeyTick, now, last) != last) return;
        try { HotkeyPressed?.Invoke(); } catch { }
    }

    // Reintenta reservar la tecla si al inicio estaba ocupada por otra app.
    private void RetryHotkeyRegistration()
    {
        if (!_hotkeyActive && _pendingVk != 0 && _hwnd != IntPtr.Zero)
        {
            var now = Environment.TickCount64;
            var lastRetry = Interlocked.Read(ref _lastHotkeyRetryTick);
            if (lastRetry == 0 || now - lastRetry >= 3000)
            {
                Interlocked.Exchange(ref _lastHotkeyRetryTick, now);
                var registered = false;
                lock (_hotkeyLock)
                {
                    if (!_hotkeyActive && _pendingVk != 0 && _hwnd != IntPtr.Zero)
                    {
                        registered = _hotkeyActive = RegisterHotKey(_hwnd, HotkeyId, 0, _pendingVk);
                    }
                }
                if (registered)
                    LogFile.Append("Tecla global reservada correctamente (RegisterHotKey).");
            }
        }
    }

    private void OnTimer()
    {
        if (_disposed) return;
        RetryHotkeyRegistration();
        var cw = GetConsoleWindow();
        if (IsIconic(cw) && !_hidden)
            HideToTray();
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var t = _active;
        if (msg == ShowMsg)
        {
            t?.ShowConsole();
            return IntPtr.Zero;
        }
        if (msg == 0x0312) // WM_HOTKEY
        {
            t?.TriggerHotkey();
            return IntPtr.Zero;
        }
        if (msg == 0x0113) // WM_TIMER
        {
            t?.OnTimer();
            return IntPtr.Zero;
        }
        if (msg == TrayMsg)
        {
            var l = (uint)lParam;
            if (l == 0x0205) // WM_RBUTTONUP
                t?.ShowContextMenu();
            else if (l == 0x0203) // WM_LBUTTONDBLCLK
                t?.Toggle();
            return IntPtr.Zero;
        }
        if (msg == 0x0111) // WM_COMMAND
        {
            var cmd = (ushort)((ulong)wParam & 0xFFFF);
            if (cmd == 1) t?.ShowConsole();
            else if (cmd == 2) t?.ExitRequested?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == ShutdownMsg)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Show() => ShowConsole();
    public void Hide() => HideToTray();

    private void Toggle()
    {
        if (_hidden) ShowConsole();
        else HideToTray();
    }

    private void ShowConsole()
    {
        var cw = GetConsoleWindow();
        if (!_hidden)
        {
            if (cw != IntPtr.Zero)
            {
                if (IsIconic(cw)) ShowWindow(cw, 9 /*SW_RESTORE*/);
                SetForegroundWindow(cw);
            }
            return;
        }
        _hidden = false;
        ShowWindow(cw, 9 /*SW_RESTORE*/);
        SetForegroundWindow(cw);
    }

    private void HideToTray()
    {
        if (_hidden) return;
        _hidden = true;
        ShowWindow(GetConsoleWindow(), 0 /*SW_HIDE*/);
        var msg = _pendingVk != 0
            ? "Doble clic en este icono para volver. La tecla de disparo sigue activa."
            : "Doble clic en este icono para volver. El servidor sigue activo.";
        ShowBalloon("ListenerSound sigue en segundo plano", msg);
    }

    private void ShowContextMenu()
    {
        SetForegroundWindow(_hwnd);
        var menu = CreatePopupMenu();
        AppendMenu(menu, 0x0 /*MF_STRING*/, 1, "Abrir ListenerSound");
        AppendMenu(menu, 0x0 /*MF_STRING*/, 2, "Salir");
        GetCursorPos(out var pt);
        // TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY
        var cmd = TrackPopupMenu(menu, 0x100 | 0x2 | 0x80, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        DestroyMenu(menu);
        if (cmd == 1) ShowConsole();
        else if (cmd == 2) ExitRequested?.Invoke();
    }

    private void AddTrayIcon()
    {
        var nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = TrayMsg,
            hIcon = _hIcon,
            szTip = "ListenerSound - doble clic para abrir"
        };
        Shell_NotifyIcon(0 /*NIM_ADD*/, ref nid);
        nid.uVersion = 4; // NOTIFYICON_VERSION_4
        Shell_NotifyIcon(0x80000004 /*NIM_SETVERSION*/, ref nid);
    }

    private void ShowBalloon(string title, string text)
    {
        var nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NIF_INFO,
            dwInfoFlags = 0x1 /*NIIF_INFO*/,
            szInfoTitle = title,
            szInfo = text
        };
        Shell_NotifyIcon(1 /*NIM_MODIFY*/, ref nid);
    }

    private void Cleanup()
    {
        StopPolling();
        if (_hwnd != IntPtr.Zero)
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = TrayIconId
            };
            Shell_NotifyIcon(2 /*NIM_DELETE*/, ref nid);
            UnregisterHotKey(_hwnd, HotkeyId);
            KillTimer(_hwnd, new IntPtr(TimerId));
        }
        if (_hIcon != IntPtr.Zero)
            DestroyIcon(_hIcon);
    }

    private static bool CtrlHandler(uint ctrlType)
    {
        // CTRL_CLOSE_EVENT (2): el sistema termina el proceso cuando el handler
        // retorna, aunque devuelva TRUE. No se puede cancelar el cierre de la
        // ventana de consola; se relanza una instancia oculta en segundo plano
        // para que el servidor/cliente siga funcionando en la bandeja.
        if (ctrlType == 2)
        {
            _active?.RelaunchInBackground();
            return true;
        }
        return false;
    }

    private void RelaunchInBackground()
    {
        if (string.IsNullOrEmpty(_relaunchMode)) return;
        if (Interlocked.Exchange(ref _relaunching, 1) != 0) return;
        try
        {
            if (!TryLaunchHidden(_relaunchMode))
                LogFile.Append("No se pudo relanzar ListenerSound en segundo plano.");
        }
        catch (Exception ex)
        {
            LogFile.Append($"Error relanzando en segundo plano: {ex.Message}");
        }
    }

    private static bool TryLaunchHidden(string mode)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;

        var commandLine = new StringBuilder();
        commandLine.Append('"').Append(exe).Append('"');
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var rawArgs = Environment.GetCommandLineArgs();
            if (rawArgs.Length > 0)
                commandLine.Append(" \"").Append(Path.GetFullPath(rawArgs[0])).Append('"');
        }
        commandLine.Append(' ').Append(mode).Append(" --background --relaunch");

        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = StartfUseShowWindow,
            wShowWindow = SwHide
        };

        if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateNewConsole, IntPtr.Zero, Environment.CurrentDirectory, ref si, out var pi))
            return false;

        CloseHandle(pi.hProcess);
        CloseHandle(pi.hThread);
        return true;
    }

    private static uint VkFromKey(string? keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName)) return 0;

        if (keyName.Length > 1 && (keyName[0] == 'F' || keyName[0] == 'f'))
        {
            if (int.TryParse(keyName.AsSpan(1), out var n) && n >= 1 && n <= 24)
                return 0x70u + (uint)(n - 1); // VK_F1 + offset
        }

        if (Enum.TryParse<ConsoleKey>(keyName, true, out var consoleKey))
        {
            return (uint)consoleKey;
        }

        if (string.Equals(keyName, "Space", StringComparison.OrdinalIgnoreCase)) return 0x20u;
        if (string.Equals(keyName, "Esc", StringComparison.OrdinalIgnoreCase)) return 0x1Bu;
        if (string.Equals(keyName, "Return", StringComparison.OrdinalIgnoreCase)) return 0x0Du;

        if (keyName.Length == 1)
        {
            var c = char.ToUpperInvariant(keyName[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                return (uint)c;
        }

        return 0u;
    }

    private IntPtr LoadAppIcon()
    {
        try
        {
            var path = Environment.ProcessPath ?? AppContext.BaseDirectory;
            ExtractIconEx(path, 0, out var large, out var small, 1);
            return large != IntPtr.Zero ? large : small;
        }
        catch { return IntPtr.Zero; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPolling();
        try { if (_pumpThread != null) PostMessage(_hwnd, ShutdownMsg, IntPtr.Zero, IntPtr.Zero); } catch { }
        try { _pumpThread?.Join(1500); } catch { }
        try { if (_ctrlHandler != null) SetConsoleCtrlHandler(_ctrlHandler, false); } catch { }
        try { _showEvent?.Set(); } catch { }
        try { _showSignalThread?.Join(500); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        if (_active == this) _active = null;
    }
// ---------- P/Invoke ----------
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool ConsoleCtrlHandlerDelegate(uint dwCtrlType);

    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClass(ref WNDCLASS lp);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint dwExStyle, string className, string winName,
        uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr id, uint elapse, IntPtr fn);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, IntPtr id);

    [DllImport("user32.dll")]
    private static extern bool PostQuitMessage(int code);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, uint id, string text);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerDelegate handler, bool add);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }
    }