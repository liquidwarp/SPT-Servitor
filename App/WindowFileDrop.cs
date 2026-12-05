using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;

namespace Servitor;

internal sealed class WindowFileDrop
{
    private readonly nint window;
    private readonly SubclassProc procedure;
    private readonly Action<string[]> dropped;

    public WindowFileDrop(Window owner, Action<string[]> dropped)
    {
        window = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        this.dropped = dropped;
        procedure = WindowMessage;
        if (!SetWindowSubclass(window, procedure, 1, 0)) throw new Win32Exception();
        owner.Closed += (_, _) =>
        {
            SetEnabled(false);
            RemoveWindowSubclass(window, procedure, 1);
        };
    }

    public void SetEnabled(bool enabled) => DragAcceptFiles(window, enabled);

    private nint WindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        const uint WM_DROPFILES = 0x0233;
        if (message != WM_DROPFILES) return DefSubclassProc(hwnd, message, wParam, lParam);
        var drop = (nint)wParam;
        string[] paths;
        try
        {
            paths = new string[DragQueryFile(drop, uint.MaxValue, null, 0)];
            for (uint i = 0; i < paths.Length; i++)
            {
                uint capacity = DragQueryFile(drop, i, null, 0) + 1;
                var path = new StringBuilder(checked((int)capacity));
                DragQueryFile(drop, i, path, capacity);
                paths[i] = path.ToString();
            }
        }
        finally { DragFinish(drop); }
        dropped(paths);
        return 0;
    }

    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(nint hwnd, bool accept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(nint drop, uint index, StringBuilder? path, uint capacity);
    [DllImport("shell32.dll")]
    private static extern void DragFinish(nint drop);
}
