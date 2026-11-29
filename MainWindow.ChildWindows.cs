using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace QuadBrowserLite;

public partial class MainWindow
{
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconQuestion = 0x00000020;
    private const uint MbDefButton2 = 0x00000100;
    private const uint MbTopMost = 0x00040000;
    private const int IdYes = 6;

    private readonly List<Window> _childWindows = new();
    private readonly Dictionary<Window, string> _childWindowSlots = new();
    private bool _isConfirmingClose;

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int NativeMessageBox(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (sender is not CoreWebView2 sourceCore ||
            !_slotsByCore.TryGetValue(sourceCore, out var ownerSlot))
        {
            e.Handled = true;
            return;
        }

        var deferral = e.GetDeferral();
        var childView = new WebView2();
        var childWindow = new Window
        {
            Title = $"QuadBrowserLite - 別ウィンドウ（{ownerSlot}）",
            Width = 1000,
            Height = 700,
            Content = childView
        };

        childWindow.Closed += (_, _) =>
        {
            _childWindows.Remove(childWindow);
            _childWindowSlots.Remove(childWindow);
            try
            {
                if (childView.CoreWebView2 is CoreWebView2 childCore) _slotsByCore.Remove(childCore);
            }
            catch { /* WebView2異常終了時は無視 */ }
            childView.Dispose();
        };

        _childWindows.Add(childWindow);
        _childWindowSlots[childWindow] = ownerSlot;
        try
        {
            childWindow.Show();
            await childView.EnsureCoreWebView2Async(
                sourceCore.Environment,
                CreatePrivateOptions(sourceCore.Environment));
            var childCore = childView.CoreWebView2;
            _slotsByCore[childCore] = ownerSlot;
            childCore.NewWindowRequested += OnNewWindowRequested;
            childCore.Settings.AreBrowserAcceleratorKeysEnabled = true;
            childCore.Settings.IsStatusBarEnabled = false;
            e.NewWindow = childCore;
            e.Handled = true;
        }
        catch (Exception ex)
        {
            childWindow.Close();
            e.Handled = true;
            MessageBox.Show(this, $"別ウィンドウを開けませんでした:\n{ex.Message}",
                "QuadBrowserLite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { deferral.Complete(); }
    }

    // 強制復旧時、対象パネルの子ウィンドウを前面に出してから最前面で確認する
    private bool ConfirmCloseChildWindowsForPane(string slot)
    {
        var targets = _childWindows
            .Where(window => _childWindowSlots.TryGetValue(window, out var ownerSlot) && ownerSlot == slot)
            .ToList();
        if (targets.Count == 0) return true;

        foreach (var childWindow in targets)
        {
            if (childWindow.WindowState == WindowState.Minimized)
                SystemCommands.RestoreWindow(childWindow);
            childWindow.Activate();
        }

        int result = NativeMessageBox(
            new WindowInteropHelper(targets[^1]).Handle,
            $"この画面から開いた別ウィンドウが {targets.Count} 個あります。\\n"
            + "強制復旧を実行すると、これらの別ウィンドウは閉じられます。\\n"
            + "実行しますか？",
            "QuadBrowserLite",
            MbYesNo | MbIconQuestion | MbDefButton2 | MbTopMost);
        return result == IdYes;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_isConfirmingClose)
        {
            e.Cancel = true;
            return;
        }
        if (_childWindows.Count == 0) return;

        foreach (var childWindow in _childWindows)
        {
            if (childWindow.WindowState == WindowState.Minimized)
                SystemCommands.RestoreWindow(childWindow);
            childWindow.Activate();
        }

        _isConfirmingClose = true;
        int result = NativeMessageBox(
            new WindowInteropHelper(_childWindows[^1]).Handle,
            $"別ウィンドウが {_childWindows.Count} 個開いています。\n"
            + "メインウィンドウを閉じると、別ウィンドウもすべて閉じます。\n"
            + "よろしいですか？",
            "QuadBrowserLite",
            MbYesNo | MbIconQuestion | MbDefButton2 | MbTopMost);
        _isConfirmingClose = false;
        if (result != IdYes)
        {
            e.Cancel = true;
            return;
        }
        for (int i = _childWindows.Count - 1; i >= 0; i--) _childWindows[i].Close();
    }
}