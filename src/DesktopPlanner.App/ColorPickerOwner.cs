using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace DesktopPlanner.App;

internal sealed record ColorPickerOwner(nint Handle) : Forms.IWin32Window
{
    internal Forms.DialogResult ShowDialog(Forms.ColorDialog picker)
    {
        ComponentDispatcher.PushModal();
        try { return picker.ShowDialog(this); }
        finally { ComponentDispatcher.PopModal(); }
    }
}
