using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LocalLink.Desktop;

public sealed class ClipboardWatcher : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private HwndSource? _source;
    private IntPtr _hwnd;
    private string _lastText = "";
    private string _suppressedText = "";
    private DateTime _suppressedUntil = DateTime.MinValue;

    public event Action<string>? ClipboardTextChanged;

    public void Attach(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
        AddClipboardFormatListener(_hwnd);
        try
        {
            if (System.Windows.Clipboard.ContainsText())
                _lastText = System.Windows.Clipboard.GetText();
        }
        catch { }
    }

    public void SetTextSuppressingEcho(string text)
    {
        _suppressedText = text;
        _suppressedUntil = DateTime.UtcNow.AddSeconds(3);
        _lastText = text;
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    var text = System.Windows.Clipboard.GetText();
                    if (!string.IsNullOrEmpty(text))
                    {
                        if (DateTime.UtcNow < _suppressedUntil && text == _suppressedText)
                            return IntPtr.Zero;
                        if (text != _lastText)
                        {
                            _lastText = text;
                            ClipboardTextChanged?.Invoke(text);
                        }
                    }
                }
            }
            catch { }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            RemoveClipboardFormatListener(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        _source?.RemoveHook(WndProc);
    }
}
