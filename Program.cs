// Klavisha — нативное Windows-приложение на C# (.NET 8 + WinForms)
// Ноль внешних пакетов, ноль сетевых обращений, ноль телеметрии.
// Сборка в один автономный .exe:
//   dotnet publish -c Release -r win-x64 --self-contained true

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
    private const string ScopeMode        = "selection-or-line";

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
    private bool _paused;
    private long _lastPressTicks;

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
            if (_paused) return;
            if (IsActiveProcessExcluded()) return;
            RunConversion(id == 2);
        });

        RegisterHotKey(_window.Handle, 1, PrimaryModifiers, PrimaryVk);
        RegisterHotKey(_window.Handle, 2, CaseModifiers, CaseVk);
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
        long now = Environment.TickCount64;
        bool doubleTap = DoubleTapFullLine && (now - _lastPressTicks < 450);
        _lastPressTicks = now;

        IDataObject? backup = null;
        if (RestoreClipboard)
        {
            try { backup = Clipboard.GetDataObject(); } catch { }
        }

        string text = CaptureSelection();
        if (string.IsNullOrEmpty(text))
        {
            if (onlyInvertCase)
                SendCtrlShiftLeft();
            else if (ScopeMode == "always-all")
                SendCtrlKey(0x41); // Ctrl+A
            else if (ScopeMode == "selection-or-line" || doubleTap)
                SendShiftHome();
            else
                SendCtrlShiftLeft();

            Thread.Sleep(35);
            text = CaptureSelection();
        }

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

            if (converted != text)
            {
                try
                {
                    Clipboard.SetText(converted);
                    Thread.Sleep(25);
                    SendCtrlKey(0x56); // Ctrl+V
                    if (PlaySound)
                        System.Media.SystemSounds.Asterisk.Play();
                }
                catch { }
            }
        }

        if (RestoreClipboard && backup != null)
        {
            Thread.Sleep(90);
            try { Clipboard.SetDataObject(backup, true); } catch { }
        }
    }

    private static string CaptureSelection()
    {
        try { Clipboard.Clear(); } catch { }
        SendCtrlKey(0x43); // Ctrl+C
        for (int i = 0; i < 12; i++)
        {
            Thread.Sleep(20);
            try
            {
                if (Clipboard.ContainsText())
                    return Clipboard.GetText();
            }
            catch { }
        }
        return string.Empty;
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
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd != IntPtr.Zero)
            PostMessage(hwnd, 0x0050, IntPtr.Zero, hkl); // WM_INPUTLANGCHANGEREQUEST
    }

    private static void SendCtrlKey(byte vk)
    {
        keybd_event(0x11, 0, 0, UIntPtr.Zero); // Ctrl down
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
        keybd_event(0x11, 0, 2, UIntPtr.Zero); // Ctrl up
    }

    private static void SendCtrlShiftLeft()
    {
        keybd_event(0x11, 0, 0, UIntPtr.Zero); // Ctrl
        keybd_event(0x10, 0, 0, UIntPtr.Zero); // Shift
        keybd_event(0x25, 0, 0, UIntPtr.Zero); // Left
        keybd_event(0x25, 0, 2, UIntPtr.Zero);
        keybd_event(0x10, 0, 2, UIntPtr.Zero);
        keybd_event(0x11, 0, 2, UIntPtr.Zero);
    }

    private static void SendShiftHome()
    {
        keybd_event(0x10, 0, 0, UIntPtr.Zero); // Shift
        keybd_event(0x24, 0, 0, UIntPtr.Zero); // Home
        keybd_event(0x24, 0, 2, UIntPtr.Zero);
        keybd_event(0x10, 0, 2, UIntPtr.Zero);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, nint lParam);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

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
