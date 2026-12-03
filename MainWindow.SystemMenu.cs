using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace QuadBrowserLite;

public partial class MainWindow
{
    private const int WmSysCommand = 0x0112;
    private const int ScClose = 0xF060;
    private const int MfByCommand = 0x00000000;
    private const int MfString = 0x00000000;
    private const int MfSeparator = 0x00000800;
    private const int MfByPosition = 0x00000400;
    private const int MfPopup = 0x00000010;
    private const int MfMenuBarBreak = 0x00000020;
    private const int MfGrayed = 0x00000001;
    private const int VkControl = 0x11;
    private const int VkShift = 0x10;
    private const uint AppendPosition = 0xFFFFFFFF;
    private const int SysMenuSettingsId = 0x1000;
    private const int SysMenuReloadBaseId = 0x1010;
    private const int SysMenuReloadStep = 0x10;

    private IntPtr _systemMenu;
    private IntPtr _reloadMenu;
    private bool _isInitializing = true;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool InsertMenu(IntPtr hMenu, uint uPosition, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ModifyMenu(IntPtr hMenu, uint uPosition, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr hMenu);
    [DllImport("user32.dll")]
    private static extern IntPtr GetSubMenu(IntPtr hMenu, int nPos);
    [DllImport("user32.dll")]
    private static extern bool RemoveMenu(IntPtr hMenu, uint uPosition, uint uFlags);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _systemMenu = GetSystemMenu(handle, false);
        if (_systemMenu != IntPtr.Zero)
        {
            _reloadMenu = CreateReloadMenu();
            InsertMenu(_systemMenu, ScClose, MfByCommand | MfString | MfPopup, (UIntPtr)(ulong)_reloadMenu.ToInt64(), "更新");
            InsertMenu(_systemMenu, ScClose, MfByCommand | MfSeparator, UIntPtr.Zero, null);
            InsertMenu(_systemMenu, ScClose, MfByCommand | MfString, (UIntPtr)SysMenuSettingsId, "設定...");
            InsertMenu(_systemMenu, ScClose, MfByCommand | MfSeparator, UIntPtr.Zero, null);
            UpdateSystemMenuState();
        }
        var source = HwndSource.FromHwnd(handle);
        source?.AddHook(WndProc);
    }

    private static IntPtr CreateReloadMenu()
    {
        var menu = CreatePopupMenu();
        foreach (int index in new[] { 0, 2, 1, 3 })
        {
            if (index >= 2) InsertMenu(menu, AppendPosition, MfByPosition | MfSeparator, UIntPtr.Zero, null);
            int flags = MfByPosition | MfString;
            if (index == 1) flags |= MfMenuBarBreak;
            var id = (UIntPtr)(SysMenuReloadBaseId + index * SysMenuReloadStep);
            InsertMenu(menu, AppendPosition, (uint)flags, id, PaneSlots.All[index]);
        }
        return menu;
    }

    private void UpdateSystemMenuState()
    {
        if (_systemMenu == IntPtr.Zero) return;
        uint grayed = _isInitializing ? (uint)MfGrayed : 0;
        ModifyMenu(_systemMenu, SysMenuSettingsId, MfByCommand | MfString | grayed,
            (UIntPtr)SysMenuSettingsId, _isInitializing ? "設定...（起動待ち）" : "設定...");
        for (int i = 0; i < GetMenuItemCount(_systemMenu); i++)
        {
            if (GetSubMenu(_systemMenu, i) == _reloadMenu)
            {
                RemoveMenu(_systemMenu, (uint)i, MfByPosition);
                InsertMenu(_systemMenu, (uint)i, MfByPosition | MfString | MfPopup | grayed,
                    (UIntPtr)(ulong)_reloadMenu.ToInt64(), _isInitializing ? "更新（起動待ち）" : "更新");
                break;
            }
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmSysCommand) return IntPtr.Zero;
        int command = (int)(wParam.ToInt64() & 0xFFF0);
        int reloadIndex = (command - SysMenuReloadBaseId) / SysMenuReloadStep;
        bool isReload = command >= SysMenuReloadBaseId && reloadIndex < PaneSlots.All.Length;
        if (!isReload && command != SysMenuSettingsId) return IntPtr.Zero;
        handled = true;
        if (_isInitializing || _isConfirming) return IntPtr.Zero;

        if (isReload)
        {
            var slot = PaneSlots.All[reloadIndex];
            bool controlPressed = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
            bool shiftPressed = (GetAsyncKeyState(VkShift) & 0x8000) != 0;
            bool forceRecovery = controlPressed;
            bool resetData = controlPressed && shiftPressed;
            SetTitleStatus($"修飾キー確認: Shift={(shiftPressed ? "ON" : "OFF")}, Ctrl={(controlPressed ? "ON" : "OFF")}");
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (forceRecovery) _ = ForceRecoverPaneAsync(slot, resetData);
                else ReloadPane(slot);
            }));
        }
        else Dispatcher.BeginInvoke(new Action(OpenSettingsDialog));
        return IntPtr.Zero;
    }
}