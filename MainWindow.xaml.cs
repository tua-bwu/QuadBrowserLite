using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace QuadBrowserLite;

public partial class MainWindow : Window
{
    private const double MinPaneSize = 120.0;
    private readonly List<string> _tempDirs = new();
    private readonly Dictionary<string, string> _userDataDirsBySlot = new();
    private readonly Dictionary<string, WebView2> _viewsBySlot = new();
    private readonly Dictionary<CoreWebView2, string> _slotsByCore = new();
    private readonly HashSet<string> _recoveringSlots = new(StringComparer.Ordinal);
    private List<AiPreset> _presets = new();
    private List<PaneConfig> _currentConfigs = new();
    private bool _isClosed;
    private string _titleStatus = "起動中";
    // TEST ブランチのビルドだけ、タイトルに更新日時と状態を表示する(値はビルド時に埋め込む)
    private static readonly bool IsTestBuild = GetBuildMetadata("SourceBranch") == "TEST";
    private static readonly string SourceTimeText = FormatSourceTime(GetBuildMetadata("SourceTime"));
    private readonly DispatcherTimer _titleStatusReset = new() { Interval = TimeSpan.FromSeconds(6) };

    public MainWindow()
    {
        InitializeComponent();
        ConfigureTitleBar();
        PrivateDataCleaner.DeleteLeftovers();
        LeftCol.MinWidth = RightCol.MinWidth = MinPaneSize;
        TopRow.MinHeight = BottomRow.MinHeight = MinPaneSize;
        _viewsBySlot[PaneSlots.TopLeft] = WvTopLeft;
        _viewsBySlot[PaneSlots.TopRight] = WvTopRight;
        _viewsBySlot[PaneSlots.BottomLeft] = WvBottomLeft;
        _viewsBySlot[PaneSlots.BottomRight] = WvBottomRight;
        var loaded = PaneConfigLoader.Load();
        _presets = loaded.Presets;
        _currentConfigs = loaded.InitialPanes;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private void ConfigureTitleBar()
    {
        _titleStatusReset.Tick += (_, _) =>
        {
            _titleStatusReset.Stop();
            _titleStatus = "通常動作";
            UpdateTitleBar();
        };
        UpdateTitleBar();
    }

    private void SetTitleStatus(string phrase)
    {
        _titleStatus = phrase;
        _titleStatusReset.Stop();
        _titleStatusReset.Start();
        UpdateTitleBar();
    }

    private void UpdateTitleBar()
    {
        if (!IsTestBuild) return;
        Title = $"QuadBrowserLite | 更新 {SourceTimeText} | {_titleStatus}";
    }

    private static string? GetBuildMetadata(string key) =>
        typeof(MainWindow).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value;

    private static string FormatSourceTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy/MM/dd HH:mm:ss 'JST'", CultureInfo.InvariantCulture)
            : "日時不明";

    private void OnCrossPointDragDelta(object sender, DragDeltaEventArgs e)
    {
        double totalWidth = LeftCol.ActualWidth + RightCol.ActualWidth;
        if (totalWidth > MinPaneSize * 2)
        {
            double newLeft = Math.Clamp(LeftCol.ActualWidth + e.HorizontalChange, MinPaneSize, totalWidth - MinPaneSize);
            double newRight = totalWidth - newLeft;
            LeftCol.Width = new GridLength(newLeft, GridUnitType.Star);
            RightCol.Width = new GridLength(newRight, GridUnitType.Star);
        }
        double totalHeight = TopRow.ActualHeight + BottomRow.ActualHeight;
        if (totalHeight > MinPaneSize * 2)
        {
            double newTop = Math.Clamp(TopRow.ActualHeight + e.VerticalChange, MinPaneSize, totalHeight - MinPaneSize);
            double newBottom = totalHeight - newTop;
            TopRow.Height = new GridLength(newTop, GridUnitType.Star);
            BottomRow.Height = new GridLength(newBottom, GridUnitType.Star);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var errors = new List<string>();
        foreach (var cfg in _currentConfigs)
        {
            if (_isClosed) return;
            if (_viewsBySlot.TryGetValue(cfg.SlotLabel, out var view))
            {
                try { await InitPrivateWebViewAsync(view, cfg.Url, cfg.SlotLabel); }
                catch (Exception ex) { errors.Add($"{cfg.SlotLabel}: {ex.Message}"); }
            }
        }
        if (_isClosed) return;
        _isInitializing = false;
        UpdateSystemMenuState();
        SetTitleStatus("起動完了");
        if (errors.Count > 0)
        {
            MessageBox.Show(this, "画面を準備できませんでした:\n" + string.Join("\n", errors),
                "QuadBrowserLite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task InitPrivateWebViewAsync(WebView2 webView, string initialUrl, string slot)
    {
        // 強制復旧でも通常は同じフォルダを使う(InPrivate の Cookie などは引き継がれない)
        if (!_userDataDirsBySlot.TryGetValue(slot, out var userDataDir))
        {
            userDataDir = PrivateDataCleaner.NewDirectoryPath();
            _userDataDirsBySlot[slot] = userDataDir;
            _tempDirs.Add(userDataDir);
        }
        var env = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataDir,
            options: new CoreWebView2EnvironmentOptions());
        await webView.EnsureCoreWebView2Async(env, CreatePrivateOptions(env));
        var core = webView.CoreWebView2;
        _slotsByCore[core] = slot;
        core.NewWindowRequested += OnNewWindowRequested;
        core.Settings.AreBrowserAcceleratorKeysEnabled = true;
        core.Settings.IsStatusBarEnabled = false;
        NavigateSafely(webView, initialUrl);
    }

    private static CoreWebView2ControllerOptions CreatePrivateOptions(CoreWebView2Environment env)
    {
        var options = env.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        return options;
    }

    private static void NavigateSafely(WebView2 view, string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            view.Source = new Uri("about:blank");
            return;
        }
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) view.Source = uri;
    }

    private void ReloadPane(string slot)
    {
        if (_recoveringSlots.Contains(slot) ||
            !_viewsBySlot.TryGetValue(slot, out var view) ||
            view.CoreWebView2 == null) return;
        var config = _currentConfigs.Find(c => c.SlotLabel == slot);
        if (config == null) return;
        try
        {
            if (string.IsNullOrWhiteSpace(config.Url)) view.CoreWebView2.Navigate("about:blank");
            else if (Uri.TryCreate(config.Url, UriKind.Absolute, out var uri)) view.CoreWebView2.Navigate(uri.AbsoluteUri);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"{slot}を更新できませんでした:\n{ex.Message}",
                "QuadBrowserLite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // Ctrl+更新で既存データを維持し、Ctrl+Shift+更新で対象パネルのデータを初期化する
    private async Task ForceRecoverPaneAsync(string slot, bool resetData)
    {
        if (!_recoveringSlots.Add(slot)) return;
        try
        {
            if (!_viewsBySlot.TryGetValue(slot, out var oldView))
                throw new InvalidOperationException("対象パネルが見つかりません。");

            if (!ConfirmCloseChildWindowsForPane(slot) || _isClosed) return;

            // 初期化モードは起動直後と同じく設定URLから始める(閲覧中のページは引き継がない)
            string restoreUrl = resetData ? GetConfiguredPaneUrl(slot) : GetCurrentPaneUrl(oldView, slot);
            _userDataDirsBySlot.TryGetValue(slot, out var oldUserDataDir);
            int? browserProcessId = GetBrowserProcessId(oldView);
            // 同じプロセスIDを他パネルが使用している場合は、絶対に終了させない
            var otherPaneProcessIds = _viewsBySlot
                .Where(pair => pair.Key != slot)
                .Select(pair => GetBrowserProcessId(pair.Value))
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToHashSet();

            CloseChildWindowsForPane(slot);
            try
            {
                if (oldView.CoreWebView2 is CoreWebView2 oldCore) _slotsByCore.Remove(oldCore);
            }
            catch { /* 異常終了していても再生成を続ける */ }

            int row = Grid.GetRow(oldView);
            int column = Grid.GetColumn(oldView);
            int rowSpan = Grid.GetRowSpan(oldView);
            int columnSpan = Grid.GetColumnSpan(oldView);
            var margin = oldView.Margin;
            var horizontalAlignment = oldView.HorizontalAlignment;
            var verticalAlignment = oldView.VerticalAlignment;
            MainGrid.Children.Remove(oldView);
            oldView.Dispose();
            _viewsBySlot.Remove(slot);

            // 終了できなくても画面は作り直す。その場合は新しいフォルダを使う
            string? stopError = null;
            try { await StopBrowserProcessAsync(browserProcessId, otherPaneProcessIds); }
            catch (Exception ex)
            {
                stopError = ex.Message;
            }

            // 初期化モードでは既存フォルダーを再利用しない。
            // プロセス終了を確認できた場合のみ旧フォルダーの削除を試みる。
            string? resetWarning = null;
            if (resetData)
            {
                _userDataDirsBySlot.Remove(slot);
                if (stopError == null && !string.IsNullOrWhiteSpace(oldUserDataDir))
                {
                    try
                    {
                        if (Directory.Exists(oldUserDataDir))
                            Directory.Delete(oldUserDataDir, recursive: true);
                    }
                    catch (Exception ex)
                    {
                        // 新しいフォルダーは別途作成するため、旧フォルダーの削除失敗で再利用はしない
                        resetWarning = ex.Message;
                    }
                }
            }
            else if (stopError != null)
            {
                // 旧プロセスが残った可能性があるため、次の初期化では新しいフォルダーを使う
                _userDataDirsBySlot.Remove(slot);
            }

            // 待っている間に本体が閉じられた場合は何もしない
            if (_isClosed) return;

            var newView = new WebView2
            {
                Margin = margin,
                HorizontalAlignment = horizontalAlignment,
                VerticalAlignment = verticalAlignment
            };
            Grid.SetRow(newView, row);
            Grid.SetColumn(newView, column);
            Grid.SetRowSpan(newView, rowSpan);
            Grid.SetColumnSpan(newView, columnSpan);
            MainGrid.Children.Add(newView);
            _viewsBySlot[slot] = newView;
            await InitPrivateWebViewAsync(newView, restoreUrl, slot);

            if ((stopError != null || resetWarning != null) && !_isClosed)
            {
                var warnings = new List<string>();
                if (stopError != null)
                    warnings.Add($"古いブラウザを終了できませんでした: {stopError}");
                if (resetWarning != null)
                    warnings.Add($"古いデータフォルダーを削除できませんでした（新しいフォルダーで起動しています）: {resetWarning}");
                MessageBox.Show(this,
                    $"{slot}は作り直しましたが、注意事項があります:\n" + string.Join("\n", warnings),
                    "QuadBrowserLite", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            if (_isClosed) return;
            MessageBox.Show(this,
                $"{slot}の強制復旧に失敗しました:\n{ex.Message}\n\n他の画面はそのまま使用できます。",
                "QuadBrowserLite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _recoveringSlots.Remove(slot); }
    }

    private string GetCurrentPaneUrl(WebView2 view, string slot)
    {
        try
        {
            string? current = view.CoreWebView2?.Source;
            if (!string.IsNullOrWhiteSpace(current)) return current;
        }
        catch { /* WebView2異常終了時は設定URLへフォールバック */ }
        try
        {
            if (view.Source != null) return view.Source.AbsoluteUri;
        }
        catch { /* 下の設定URLへフォールバック */ }
        return GetConfiguredPaneUrl(slot);
    }

    private string GetConfiguredPaneUrl(string slot) =>
        _currentConfigs.Find(config => config.SlotLabel == slot)?.Url ?? "about:blank";

    private static int? GetBrowserProcessId(WebView2 view)
    {
        try { return view.CoreWebView2 == null ? null : checked((int)view.CoreWebView2.BrowserProcessId); }
        catch { return null; }
    }

    private static async Task StopBrowserProcessAsync(int? processId, HashSet<int> otherPaneProcessIds)
    {
        if (!processId.HasValue) return;
        Process process;
        try { process = Process.GetProcessById(processId.Value); }
        catch (ArgumentException) { return; }
        using (process)
        {
            if (process.HasExited) return;
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                return;
            }
            catch (TimeoutException) { /* 5秒待っても終了しない場合だけ終了を試みる */ }

            if (otherPaneProcessIds.Contains(processId.Value))
                throw new InvalidOperationException("ブラウザプロセスが他のパネルと共有されているため、安全のため強制終了を中止しました。");
            try
            {
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"対象パネルのブラウザプロセスを終了できませんでした: {ex.Message}", ex);
            }
        }
    }

    private void CloseChildWindowsForPane(string slot)
    {
        var targets = _childWindows
            .Where(window => _childWindowSlots.TryGetValue(window, out var ownerSlot) && ownerSlot == slot)
            .ToList();
        foreach (var childWindow in targets) childWindow.Close();
    }

    private void OpenSettingsDialog()
    {
        if (_recoveringSlots.Count > 0) return;
        try
        {
            var dialog = new SettingsWindow(_currentConfigs, _presets) { Owner = this };
            bool applied = dialog.ShowDialog() == true;
            _presets = dialog.Presets.ToList();
            if (applied)
            {
                foreach (var newCfg in dialog.ResultConfigs)
                {
                    int index = _currentConfigs.FindIndex(cfg => cfg.SlotLabel == newCfg.SlotLabel);
                    if (index < 0) continue;
                    var oldCfg = _currentConfigs[index];
                    _currentConfigs[index] = newCfg;
                    if (string.Equals(oldCfg.SelectedAiName, newCfg.SelectedAiName, StringComparison.Ordinal) &&
                        string.Equals(PaneUrl.Normalize(oldCfg.Url), newCfg.Url, StringComparison.Ordinal)) continue;
                    if (_viewsBySlot.TryGetValue(newCfg.SlotLabel, out var view) && view.CoreWebView2 != null)
                        NavigateSafely(view, newCfg.Url);
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"設定画面を開けませんでした:\n{ex.Message}",
                "QuadBrowserLite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        var browserProcesses = new List<Process>();
        foreach (var view in _viewsBySlot.Values)
        {
            try
            {
                if (view.CoreWebView2 != null)
                    browserProcesses.Add(Process.GetProcessById((int)view.CoreWebView2.BrowserProcessId));
            }
            catch { /* すでに終了している場合は待たない */ }
            view.Dispose();
        }
        PrivateDataCleaner.DeleteAfterExit(browserProcesses, _tempDirs);
    }
}