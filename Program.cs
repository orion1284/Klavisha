// Klavisha — быстрое нативное Windows-приложение на C# (.NET 8 + WinForms)
// Ноль внешних пакетов, ноль сетевых обращений, ноль телеметрии.
// Использует SendInput со scan-кодами, KEYEVENTF_EXTENDEDKEY и прямой Win32 Clipboard API.

using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Klavisha;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, "Klavisha_Local_Switcher_Mutex", out bool isNew);
        if (!isNew) return;

        ApplicationConfiguration.Initialize();
        Application.Run(new SwitcherContext());
    }
}

internal sealed class SwitcherContext : ApplicationContext
{
    // Настройки из генератора Klavisha
    private const uint PrimaryModifiers = 0x0000;
    private const uint PrimaryVk        = 0x13; // Pause / Break
    private const uint CaseModifiers    = 0x0004;
    private const uint CaseVk           = 0x13; // Shift + Pause

    private const bool SwitchSystemLayout = true;
    private const bool RestoreClipboard   = false;
    private const bool PlaySound          = true;
    private const bool DoubleTapFullLine  = true;

    private string _scopeMode = "selection-or-line";

    private static readonly HashSet<string> ExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "keepass", "1password", "bitwarden", "mstsc", "windowsterminal", "cmd"
    };

    private static readonly string[] ExceptionPrefixes = new[]
    {
        "http://", "https://", "c:\\", "git"
    };

    private static readonly Dictionary<char, char> EnToRu = new();
    private static readonly Dictionary<char, char> RuToEn = new();

    private readonly NotifyIcon _trayIcon;
    private readonly HotkeyWindow _window;
    private readonly ToolStripMenuItem _modeWordItem;
    private readonly ToolStripMenuItem _modeLineItem;
    private readonly ToolStripMenuItem _modeAllItem;
    private bool _paused;
    private bool _busy;
    private long _lastPressTicks;
    private int _restoreGen;

    private const uint INPUT_KEYBOARD        = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP       = 0x0002;
    private const uint CF_UNICODETEXT        = 13;
    private const uint GMEM_MOVEABLE         = 0x0002;

    private const ushort VK_LSHIFT   = 0xA0;
    private const ushort VK_RSHIFT   = 0xA1;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_RCONTROL = 0xA3;
    private const ushort VK_LMENU    = 0xA4;
    private const ushort VK_RMENU    = 0xA5;
    private const ushort VK_HOME     = 0x24;
    private const ushort VK_LEFT     = 0x25;
    private const ushort VK_RIGHT    = 0x27;
    private const ushort VK_A        = 0x41;
    private const ushort VK_C        = 0x43;
    private const ushort VK_V        = 0x56;

    static SwitcherContext()
    {
        const string en = "`qwertyuiop[]asdfghjkl;'zxcvbnm,./~@#$^&QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>?";
        const string ru = "ёйцукенгшщзхъфывапролджэячсмитьбю.Ё\"№;:?ЙЦУКЕНГШЩЗХЪФЫВАПРОЛДЖЭЯЧСМИТЬБЮ,";
        for (int i = 0; i < Math.Min(en.Length, ru.Length); i++)
        {
            EnToRu[en[i]] = ru[i];
            RuToEn[ru[i]] = en[i];
        }
    }

    public SwitcherContext()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Исправить (Pause)", null, (_, _) => RunConversion(false));
        menu.Items.Add("Инверсия регистра (Shift + Pause)", null, (_, _) => RunConversion(true));
        menu.Items.Add(new ToolStripSeparator());

        var modeMenu = new ToolStripMenuItem("Без выделения брать");
        _modeWordItem = new ToolStripMenuItem("Последнее слово (Ctrl+Shift+Left)", null, (_, _) => SetScope("selection-or-word"));
        _modeLineItem = new ToolStripMenuItem("Всю строку до курсора (Shift+Home)", null, (_, _) => SetScope("selection-or-line"));
        _modeAllItem  = new ToolStripMenuItem("Всё поле (Ctrl+A)", null, (_, _) => SetScope("always-all"));
        modeMenu.DropDownItems.AddRange(new ToolStripItem[] { _modeWordItem, _modeLineItem, _modeAllItem });
        menu.Items.Add(modeMenu);
        UpdateScopeChecks();

        menu.Items.Add(new ToolStripSeparator());
        var pauseItem = new ToolStripMenuItem("Приостановить") { CheckOnClick = true };
        pauseItem.CheckedChanged += (_, _) => _paused = pauseItem.Checked;
        menu.Items.Add(pauseItem);

        menu.Items.Add("Выход", null, (_, _) => ExitThread());

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Klavisha — Pause",
            ContextMenuStrip = menu,
            Visible = true
        };

        _window = new HotkeyWindow(id =>
        {
            if (_paused || _busy) return;
            if (IsActiveProcessExcluded()) return;
            RunConversion(id == 2);
        });

        RegisterHotKey(_window.Handle, 1, PrimaryModifiers, PrimaryVk);
        RegisterHotKey(_window.Handle, 2, CaseModifiers, CaseVk);
    }

    private void SetScope(string scope)
    {
        _scopeMode = scope;
        UpdateScopeChecks();
    }

    private void UpdateScopeChecks()
    {
        _modeWordItem.Checked = _scopeMode == "selection-or-word";
        _modeLineItem.Checked = _scopeMode == "selection-or-line";
        _modeAllItem.Checked  = _scopeMode == "always-all";
    }

    protected override void ExitThreadCore()
    {
        UnregisterHotKey(_window.Handle, 1);
        UnregisterHotKey(_window.Handle, 2);
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _window.DestroyHandle();
        base.ExitThreadCore();
    }

    private void RunConversion(bool onlyInvertCase)
    {
        _busy = true;
        try
        {
            long now = Environment.TickCount64;
            bool doubleTap = DoubleTapFullLine && (now - _lastPressTicks < 450);
            _lastPressTicks = now;

            // 1. Быстрое сохранение текста из буфера (без тормозного WinForms OLE)
            string? backupText = null;
            if (RestoreClipboard)
                backupText = GetClipboardUnicodeText();

            // Сбрасываем физически зажатые модификаторы (важно для Shift+Pause)
            ReleaseModifiers();
            Thread.Sleep(5);

            // 2. Сначала быстро проверяем, выделен ли уже текст
            string? text = TryCopySelection(55);
            bool selectedByUs = false;

            if (string.IsNullOrEmpty(text))
            {
                if (onlyInvertCase)
                    SelectLastWord();
                else if (_scopeMode == "always-all")
                    SendCtrlKey(VK_A);
                else if (_scopeMode == "selection-or-line" || doubleTap)
                    SelectToLineStart();
                else
                    SelectLastWord();

                Thread.Sleep(15);
                text = TryCopySelection(110);
                selectedByUs = true;

                // Если после слова стоял пробел и выделился только пробел — расширяем на слово слева
                if (!onlyInvertCase && _scopeMode == "selection-or-word" && !doubleTap &&
                    text != null && text.Length > 0 && string.IsNullOrWhiteSpace(text))
                {
                    SelectLastWord();
                    Thread.Sleep(12);
                    string? extended = TryCopySelection(90);
                    if (!string.IsNullOrEmpty(extended))
                        text = extended;
                }
            }

            bool modified = false;
            if (!string.IsNullOrEmpty(text) && !ShouldSkip(text, onlyInvertCase))
            {
                string converted;
                if (onlyInvertCase)
                {
                    converted = InvertCase(text);
                }
                else
                {
                    bool enToRu = DetectEnToRu(text);
                    converted = MapText(text, enToRu ? EnToRu : RuToEn);
                    if (SwitchSystemLayout)
                        SwitchLayout(enToRu ? 0x04190419 : 0x04090409);
                }

                if (converted != text && SetClipboardUnicodeText(converted))
                {
                    Thread.Sleep(6);
                    SendCtrlKey(VK_V);
                    modified = true;
                    if (PlaySound)
                        System.Media.SystemSounds.Asterisk.Play();
                }
            }

            // Если выделили сами, но менять нечего — возвращаем курсор в конец выделения
            if (!modified && selectedByUs && !string.IsNullOrEmpty(text))
            {
                SendExtendedTap(VK_RIGHT);
            }

            // 3. Возвращаем прежний буфер обмена асинхронно, чтобы не тормозить ввод
            if (RestoreClipboard && backupText != null)
            {
                int myGen = Interlocked.Increment(ref _restoreGen);
                string saved = backupText;
                Task.Run(async () =>
                {
                    await Task.Delay(120).ConfigureAwait(false);
                    if (Volatile.Read(ref _restoreGen) == myGen)
                        SetClipboardUnicodeText(saved);
                });
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private string? TryCopySelection(int timeoutMs)
    {
        uint seqBefore = GetClipboardSequenceNumber();
        SendCtrlKey(VK_C);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (GetClipboardSequenceNumber() != seqBefore)
            {
                Thread.Sleep(3);
                return GetClipboardUnicodeText();
            }
            Thread.Sleep(3);
        }
        return null;
    }

    private string? GetClipboardUnicodeText()
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            if (OpenClipboard(_window.Handle))
            {
                try
                {
                    if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                        return null;
                    IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                    if (hData == IntPtr.Zero) return null;
                    IntPtr ptr = GlobalLock(hData);
                    if (ptr == IntPtr.Zero) return null;
                    try
                    {
                        return Marshal.PtrToStringUni(ptr);
                    }
                    finally
                    {
                        GlobalUnlock(hData);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            Thread.Sleep(2);
        }
        return null;
    }

    private bool SetClipboardUnicodeText(string text)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            if (OpenClipboard(_window.Handle))
            {
                try
                {
                    EmptyClipboard();
                    int bytes = (text.Length + 1) * 2;
                    IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
                    if (hGlobal == IntPtr.Zero) return false;
                    IntPtr ptr = GlobalLock(hGlobal);
                    if (ptr == IntPtr.Zero)
                    {
                        GlobalFree(hGlobal);
                        return false;
                    }
                    try
                    {
                        Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                        Marshal.WriteInt16(ptr, text.Length * 2, 0);
                    }
                    finally
                    {
                        GlobalUnlock(hGlobal);
                    }
                    if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                    {
                        GlobalFree(hGlobal);
                        return false;
                    }
                    return true;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            Thread.Sleep(2);
        }
        return false;
    }

    private static bool ShouldSkip(string text, bool onlyInvertCase)
    {
        if (onlyInvertCase) return false;
        string trimmed = text.Trim().ToLowerInvariant();
        foreach (string prefix in ExceptionPrefixes)
        {
            if (prefix.Length > 0 && trimmed.StartsWith(prefix))
                return true;
        }
        return false;
    }

    private static bool DetectEnToRu(string text)
    {
        int en = 0, ru = 0;
        foreach (char c in text)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) en += 2;
            else if ((c >= 'А' && c <= 'я') || c == 'Ё' || c == 'ё') ru += 2;
            else if ("~`@#$^&[]{}<>".Contains(c)) en += 1;
            else if (c == '№') ru += 2;
        }
        return ru <= en;
    }

    private static string MapText(string text, Dictionary<char, char> map)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            sb.Append(map.TryGetValue(c, out char mapped) ? mapped : c);
        return sb.ToString();
    }

    private static string InvertCase(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLower(c)) sb.Append(char.ToUpper(c));
            else if (char.IsUpper(c)) sb.Append(char.ToLower(c));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsActiveProcessExcluded()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return ExcludedProcesses.Contains(proc.ProcessName);
        }
        catch { return false; }
    }

    private static void SwitchLayout(nint hkl)
    {
        IntPtr target = GetFocusedWindow();
        if (target != IntPtr.Zero)
            PostMessage(target, 0x0050, IntPtr.Zero, hkl); // WM_INPUTLANGCHANGEREQUEST
    }

    private static IntPtr GetFocusedWindow()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return IntPtr.Zero;
        uint threadId = GetWindowThreadProcessId(fg, out _);
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(threadId, ref info) && info.hwndFocus != IntPtr.Zero)
            return info.hwndFocus;
        return fg;
    }

    // --- Надёжный ввод через SendInput со scan-кодами и KEYEVENTF_EXTENDEDKEY ---
    private static INPUT MakeKey(ushort vk, bool keyUp, bool extended)
    {
        uint flags = 0;
        if (extended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= KEYEVENTF_KEYUP;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = (ushort)MapVirtualKey(vk, 0),
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static void ReleaseModifiers()
    {
        var list = new List<INPUT>(6);
        foreach (ushort vk in new[] { VK_LSHIFT, VK_RSHIFT, VK_LCONTROL, VK_RCONTROL, VK_LMENU, VK_RMENU })
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                list.Add(MakeKey(vk, true, vk == VK_RCONTROL || vk == VK_RMENU));
        }
        if (list.Count > 0)
        {
            var arr = list.ToArray();
            SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        }
    }

    private static void SendCtrlKey(ushort vk)
    {
        INPUT[] downMods = { MakeKey(VK_LCONTROL, false, false) };
        INPUT[] pressKey = { MakeKey(vk, false, false), MakeKey(vk, true, false) };
        INPUT[] upMods   = { MakeKey(VK_LCONTROL, true, false) };
        int sz = Marshal.SizeOf<INPUT>();
        SendInput((uint)downMods.Length, downMods, sz);
        Thread.Sleep(4);
        SendInput((uint)pressKey.Length, pressKey, sz);
        Thread.Sleep(4);
        SendInput((uint)upMods.Length, upMods, sz);
    }

    private static void SelectLastWord()
    {
        // Обязателен KEYEVENTF_EXTENDEDKEY для VK_LEFT, иначе курсор уходит не туда
        INPUT[] downMods = { MakeKey(VK_LCONTROL, false, false), MakeKey(VK_LSHIFT, false, false) };
        INPUT[] pressKey = { MakeKey(VK_LEFT, false, true), MakeKey(VK_LEFT, true, true) };
        INPUT[] upMods   = { MakeKey(VK_LSHIFT, true, false), MakeKey(VK_LCONTROL, true, false) };
        int sz = Marshal.SizeOf<INPUT>();
        SendInput((uint)downMods.Length, downMods, sz);
        Thread.Sleep(10);
        SendInput((uint)pressKey.Length, pressKey, sz);
        Thread.Sleep(10);
        SendInput((uint)upMods.Length, upMods, sz);
    }

    private static void SelectToLineStart()
    {
        // Shift+Home не затрагивает Ctrl+Shift переключения языка
        INPUT[] downMods = { MakeKey(VK_LSHIFT, false, false) };
        INPUT[] pressKey = { MakeKey(VK_HOME, false, true), MakeKey(VK_HOME, true, true) };
        INPUT[] upMods   = { MakeKey(VK_LSHIFT, true, false) };
        int sz = Marshal.SizeOf<INPUT>();
        SendInput((uint)downMods.Length, downMods, sz);
        Thread.Sleep(10);
        SendInput((uint)pressKey.Length, pressKey, sz);
        Thread.Sleep(10);
        SendInput((uint)upMods.Length, upMods, sz);
    }

    private static void SendExtendedTap(ushort vk)
    {
        INPUT[] seq = { MakeKey(vk, false, true), MakeKey(vk, true, true) };
        SendInput((uint)seq.Length, seq, Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public Rectangle rcCaret;
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr hMem);

    private sealed class HotkeyWindow : NativeWindow
    {
        private readonly Action<int> _onHotkey;
        public HotkeyWindow(Action<int> onHotkey)
        {
            _onHotkey = onHotkey;
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) // WM_HOTKEY
                _onHotkey(m.WParam.ToInt32());
            base.WndProc(ref m);
        }
    }
}
