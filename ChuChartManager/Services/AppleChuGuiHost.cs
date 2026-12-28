using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ChuChartManager.Services;

public sealed class AppleChuGuiHost : IDisposable
{
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;

    private const long WsChild = 0x40000000L;
    private const long WsVisible = 0x10000000L;
    private const long WsClipChildren = 0x02000000L;
    private const long WsPopup = 0x80000000L;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsMaximizeBox = 0x00010000L;
    private const long WsSysMenu = 0x00080000L;

    private const long WsExDlgModalFrame = 0x00000001L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExWindowEdge = 0x00000100L;
    private const long WsExClientEdge = 0x00000200L;
    private const long WsExStaticEdge = 0x00020000L;
    private const long WsExAppWindow = 0x00040000L;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    private const int SwRestore = 9;
    private const uint WmClose = 0x0010;
    // WM_APP + 0x41..0x44 与 AppleChuConfig 约定
    private const uint WmAppUndock = 0x8041;
    private const uint WmAppDock = 0x8042;
    private const uint WmAppReembedRequest = 0x8043;
    private const uint WmAppForceClose = 0x8044;
    private const uint SmtoAbortIfHung = 0x0002;

    private const uint EventObjectCreate = 0x8000;
    private const uint EventObjectShow = 0x8002;
    private const uint WineventOutOfContext = 0x0000;
    private const int ObjidWindow = 0;

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private readonly Form _ownerForm;
    private readonly EmbeddedHostPanel _containerPanel;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _watcherLock = new();
    private readonly nint _jobHandle;
    private readonly string _themeFilePath;
    private readonly string _shadowDir;

    private Process? _process;
    private Process? _standaloneProcess;
    private nint _childHwnd;
    private string _currentExePath = "";
    private string _currentShadowPath = "";
    private string _currentTargetDir = "";
    private (long Length, DateTime LastWriteUtc)? _currentSourceStamp;
    private string _currentThemeSpec = "";
    private Rectangle _lastBounds;
    private bool _isHostVisible;
    private bool _isPageActive;
    private bool _isDetached;
    private Size _lastChildSize;
    private (int Width, int Height, int Dpi) _lastRgnKey;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _hotReloadCts;
    private bool _disposed;

    public event Action<string, string?>? StateChanged;

    public AppleChuGuiHost(Form ownerForm)
    {
        _ownerForm = ownerForm;
        _jobHandle = CreateKillOnCloseJob();
        _themeFilePath = Path.Combine(StaticSettings.AppDataDir, "applechu-theme.txt");
        _shadowDir = Path.Combine(StaticSettings.AppDataDir, "applechu-gui-runtime");
        CleanupStaleShadowFiles();
        _containerPanel = new EmbeddedHostPanel
        {
            Visible = false,
            BackColor = Color.FromArgb(0x25, 0x23, 0x24),
            TabStop = false,
        };
        _containerPanel.Resize += (_, _) => SyncChildToPanel();
        _containerPanel.ReembedRequested += () => _ = HandleLiveReembedRequestAsync();
        _ownerForm.Controls.Add(_containerPanel);
        _containerPanel.BringToFront();
    }

    public void UpdateTheme(string themeSpec, Color? backColor)
    {
        if (_disposed || string.IsNullOrWhiteSpace(themeSpec))
            return;

        if (!string.Equals(_currentThemeSpec, themeSpec, StringComparison.Ordinal))
        {
            _currentThemeSpec = themeSpec;
            WriteThemeFileSafe(themeSpec);
        }

        if (backColor.HasValue)
        {
            var nextColor = backColor.Value;
            RunOnUiThread(() =>
            {
                if (!_disposed && !_containerPanel.IsDisposed && _containerPanel.BackColor != nextColor)
                    _containerPanel.BackColor = nextColor;
            });
        }
    }

    public async Task EmbedAsync(
        string exePath,
        string targetBinDir,
        Rectangle bounds,
        bool postUpdateDlls = false,
        bool useInstallerSelectDir = false,
        bool preserveStandalone = false)
    {
        if (_disposed) return;

        await _lifecycleLock.WaitAsync();
        try
        {
            if (_disposed) return;

            if (!File.Exists(exePath))
            {
                RaiseState("missing", "未找到 AppleChuConfig.exe");
                return;
            }

            _lastBounds = bounds;
            _isPageActive = true;
            var currentStamp = TryGetFileStamp(exePath);

            var sameLiveProcess = _process is { HasExited: false }
                                  && _childHwnd != 0
                                  && IsWindow(_childHwnd)
                                  && !postUpdateDlls
                                  && !useInstallerSelectDir
                                  && string.Equals(_currentExePath, exePath, StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(_currentTargetDir, targetBinDir, StringComparison.OrdinalIgnoreCase)
                                  && currentStamp.HasValue
                                  && _currentSourceStamp == currentStamp;

            // 切页回 Mod 时保留同一目录的弹出窗口
            if (preserveStandalone
                && !postUpdateDlls
                && !useInstallerSelectDir
                && string.Equals(_currentExePath, exePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_currentTargetDir, targetBinDir, StringComparison.OrdinalIgnoreCase)
                && ((_isDetached && sameLiveProcess) || _standaloneProcess is { HasExited: false }))
            {
                RaiseState("detached", null);
                return;
            }

            if (sameLiveProcess && _isDetached)
            {
                var hostHandle = await PrepareHostPanelAsync(bounds);
                if (!_disposed && hostHandle != 0 && await TrySendHostCommandAsync(_childHwnd, WmAppDock, hostHandle))
                {
                    _isDetached = false;
                    _isHostVisible = true;
                    _lastChildSize = Size.Empty;
                    RunOnUiThread(() =>
                    {
                        if (!_disposed && !_containerPanel.IsDisposed)
                            _containerPanel.HasEmbeddedChild = true;
                    });
                    ApplyBoundsAndShow(bounds);
                    RaiseState("running", null);
                    _ = SettleChildLayoutAsync(_childHwnd, _process!);
                    return;
                }
            }
            else if (sameLiveProcess)
            {
                _isHostVisible = true;
                ApplyBoundsAndShow(bounds);
                RaiseState("running", null);
                return;
            }

            await StopInternalAsync(clearWatcher: false);
            await LaunchEmbeddedCoreAsync(
                exePath,
                targetBinDir,
                bounds,
                postUpdateDlls,
                useInstallerSelectDir,
                showContainer: true,
                stateOnReady: "running");
        }
        catch (Exception ex)
        {
            RaiseState("error", $"嵌入 AppleChuConfig 失败: {ex.Message}");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task LaunchEmbeddedCoreAsync(
        string exePath,
        string targetBinDir,
        Rectangle bounds,
        bool postUpdateDlls,
        bool useInstallerSelectDir,
        bool showContainer,
        string stateOnReady)
    {
        var hostHandle = await PrepareHostPanelAsync(bounds);
        if (_disposed || hostHandle == 0)
            return;

        if (showContainer)
            RaiseState("starting", null);

        var (shadowExe, stamp) = await PrepareShadowCopyAsync(exePath);
        if (_disposed)
            return;

        var arguments = useInstallerSelectDir
            ? $"--select-dir \"{targetBinDir}\""
            : postUpdateDlls
                ? $"--post-update-dlls \"{targetBinDir}\""
                : $"\"{targetBinDir}\"";

        var startInfo = new ProcessStartInfo
        {
            FileName = shadowExe,
            Arguments = arguments,
            WorkingDirectory = Directory.Exists(targetBinDir)
                ? targetBinDir
                : Path.GetDirectoryName(exePath) ?? "",
            UseShellExecute = false,
        };
        startInfo.Environment["APPLECHU_EMBED_PARENT"] = ((ulong)hostHandle).ToString();
        if (!string.IsNullOrEmpty(_currentThemeSpec))
        {
            WriteThemeFileSafe(_currentThemeSpec);
            startInfo.Environment["APPLECHU_THEME"] = _currentThemeSpec;
        }
        startInfo.Environment["APPLECHU_THEME_FILE"] = _themeFilePath;

        var process = Process.Start(startInfo);
        if (process == null)
        {
            RaiseState("error", "无法启动 AppleChuConfig.exe");
            return;
        }

        if (_jobHandle != 0)
            AssignProcessToJobObject(_jobHandle, process.Handle);

        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnChildProcessExited(process);

        _process = process;
        _currentExePath = exePath;
        _currentShadowPath = shadowExe;
        _currentSourceStamp = stamp;
        _currentTargetDir = targetBinDir;
        EnsureWatcher(exePath);

        var (hwnd, alreadyEmbedded) = await WaitForEmbeddedOrTopLevelWindowAsync(
            process,
            hostHandle,
            TimeSpan.FromSeconds(10));

        if (_disposed || _process != process)
        {
            TryTerminateProcess(process);
            return;
        }

        if (hwnd == 0)
        {
            await StopInternalAsync(clearWatcher: false);
            RaiseState("error", "等待 AppleChuConfig 窗口超时");
            return;
        }

        _isHostVisible = showContainer;
        if (alreadyEmbedded)
        {
            _childHwnd = hwnd;
            _containerPanel.HasEmbeddedChild = true;
            _lastChildSize = Size.Empty;
            if (showContainer)
                ApplyBoundsAndShow(bounds);
            else
                ApplyBoundsKeepHidden(bounds);
        }
        else
        {
            await AttachWindowAsync(hwnd, bounds, showContainer);
        }

        RaiseState(stateOnReady, null);
        _ = SettleChildLayoutAsync(hwnd, process);
    }

    private Task<nint> PrepareHostPanelAsync(Rectangle bounds)
    {
        var tcs = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (_disposed)
            {
                tcs.TrySetResult(0);
                return;
            }
            var clamped = ClampBounds(bounds);
            _containerPanel.Bounds = clamped;
            _containerPanel.BringToFront();
            var handle = _containerPanel.Handle;
            var hostStyle = (long)GetWindowLongPtr(handle, GwlStyle);
            SetWindowLongPtr(handle, GwlStyle, (nint)(hostStyle | WsClipChildren));
            ApplyRoundedRegion();
            tcs.TrySetResult(handle);
        });
        return tcs.Task;
    }

    private static nint FindChildWindowInHost(nint hostHandle, uint pid)
    {
        nint found = 0;
        EnumChildWindows(hostHandle, (hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid == pid)
            {
                found = hwnd;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    public void UpdateBounds(Rectangle bounds, bool showIfRunning = false)
    {
        if (_disposed) return;
        _lastBounds = bounds;
        if (showIfRunning)
            _isPageActive = true;
        if (_isDetached)
            return;
        RunOnUiThread(() =>
        {
            if (_disposed || _isDetached) return;
            var clamped = ClampBounds(bounds);
            if (clamped.Width <= 0 || clamped.Height <= 0)
                return;

            if (_containerPanel.Bounds != clamped)
                _containerPanel.Bounds = clamped;
            if (showIfRunning && _childHwnd != 0 && IsWindow(_childHwnd))
            {
                _isHostVisible = true;
                if (!_containerPanel.Visible)
                {
                    _containerPanel.BringToFront();
                    _containerPanel.Visible = true;
                }
            }
            SyncChildToPanel();
        });
    }

    public void Hide()
    {
        if (_disposed) return;
        _isPageActive = false;
        _isHostVisible = false;
        RunOnUiThread(() =>
        {
            if (!_disposed)
                _containerPanel.Visible = false;
        });
    }

    public async Task StopAsync()
    {
        if (_disposed) return;
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync(clearWatcher: true);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task OpenStandaloneAsync(string exePath, string targetBinDir)
    {
        if (_disposed || !File.Exists(exePath)) return;

        await _lifecycleLock.WaitAsync();
        try
        {
            if (_disposed || !File.Exists(exePath)) return;

            if (_isDetached && _process is { HasExited: false } && _childHwnd != 0 && IsWindow(_childHwnd))
            {
                ShowWindow(_childHwnd, SwRestore);
                SetForegroundWindow(_childHwnd);
                RaiseState("detached", null);
                return;
            }
            if (_standaloneProcess is { HasExited: false } existing)
            {
                BringProcessToFront(existing);
                RaiseState("detached", null);
                return;
            }

            if (!_isDetached
                && _process is { HasExited: false }
                && _childHwnd != 0
                && IsWindow(_childHwnd)
                && string.Equals(_currentExePath, exePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_currentTargetDir, targetBinDir, StringComparison.OrdinalIgnoreCase))
            {
                _isHostVisible = false;
                RunOnUiThread(() =>
                {
                    if (!_disposed && !_containerPanel.IsDisposed)
                    {
                        _containerPanel.HasEmbeddedChild = false;
                        _containerPanel.Visible = false;
                    }
                });

                if (await TrySendHostCommandAsync(_childHwnd, WmAppUndock, 0))
                {
                    _isDetached = true;
                    RaiseState("detached", null);
                    return;
                }
            }

            await StopInternalAsync(clearWatcher: false);
            await LaunchStandaloneCoreAsync(exePath, targetBinDir, stateMessage: null);
        }
        catch (Exception ex)
        {
            RaiseState("error", $"启动独立 AppleChuConfig 失败: {ex.Message}");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task HandleLiveReembedRequestAsync()
    {
        if (_disposed) return;

        await _lifecycleLock.WaitAsync();
        try
        {
            if (_disposed
                || !_isDetached
                || _process is not { HasExited: false }
                || _childHwnd == 0
                || !IsWindow(_childHwnd))
            {
                return;
            }

            var bounds = _lastBounds;
            var hostHandle = await PrepareHostPanelAsync(bounds);
            if (_disposed || hostHandle == 0)
                return;

            if (!await TrySendHostCommandAsync(_childHwnd, WmAppDock, hostHandle))
                return;

            _isDetached = false;
            _lastChildSize = Size.Empty;
            RunOnUiThread(() =>
            {
                if (!_disposed && !_containerPanel.IsDisposed)
                    _containerPanel.HasEmbeddedChild = true;
            });

            if (_isPageActive)
            {
                _isHostVisible = true;
                ApplyBoundsAndShow(bounds);
                RaiseState("running", null);
                _ = SettleChildLayoutAsync(_childHwnd, _process);
            }
            else
            {
                _isHostVisible = false;
                ApplyBoundsKeepHidden(bounds);
            }
        }
        catch { }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static Task<bool> TrySendHostCommandAsync(nint hwnd, uint msg, nint wParam)
    {
        // 后台线程调用避免跨进程 SetParent 回调宿主 UI 线程死锁
        return Task.Run(() =>
        {
            var res = SendMessageTimeoutW(hwnd, msg, wParam, 0, SmtoAbortIfHung, 1500, out var result);
            return res != 0 && result != 0;
        });
    }

    private async Task LaunchStandaloneCoreAsync(string exePath, string targetBinDir, string? stateMessage)
    {
        var (shadowExe, stamp) = await PrepareShadowCopyAsync(exePath);
        if (_disposed) return;

        var startInfo = new ProcessStartInfo
        {
            FileName = shadowExe,
            Arguments = $"\"{targetBinDir}\"",
            WorkingDirectory = Directory.Exists(targetBinDir)
                ? targetBinDir
                : Path.GetDirectoryName(exePath) ?? "",
            UseShellExecute = false,
        };

        var proc = Process.Start(startInfo);
        if (proc == null)
        {
            RaiseState("error", "无法启动独立 AppleChuConfig.exe");
            return;
        }

        if (_jobHandle != 0)
            AssignProcessToJobObject(_jobHandle, proc.Handle);

        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => OnStandaloneProcessExited(proc);

        _standaloneProcess = proc;
        _currentExePath = exePath;
        _currentShadowPath = shadowExe;
        _currentSourceStamp = stamp;
        _currentTargetDir = targetBinDir;
        EnsureWatcher(exePath);

        RaiseState("detached", stateMessage);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DisposeWatcher();

        var proc = _process;
        var standalone = _standaloneProcess;
        var hwnd = _childHwnd;
        _process = null;
        _standaloneProcess = null;
        _childHwnd = 0;
        _isDetached = false;

        if (hwnd != 0 && IsWindow(hwnd))
        {
            PostMessage(hwnd, WmAppForceClose, 0, 0);
            PostMessage(hwnd, WmClose, 0, 0);
        }

        DisposeProcessSync(proc);
        DisposeProcessSync(standalone);
        TryDeleteFile(_currentShadowPath);
        _currentShadowPath = "";

        if (_jobHandle != 0)
            CloseHandle(_jobHandle);

        if (!_containerPanel.IsDisposed)
            _containerPanel.Dispose();

        _lifecycleLock.Dispose();
    }

    private static void DisposeProcessSync(Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                try { proc.CloseMainWindow(); } catch { }
                if (!proc.WaitForExit(1000))
                    proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private Task AttachWindowAsync(nint hwnd, Rectangle bounds, bool showContainer)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            try
            {
                AttachWindowCore(hwnd, bounds, showContainer);
            }
            finally
            {
                tcs.TrySetResult();
            }
        });
        return tcs.Task;
    }

    private void AttachWindowCore(nint hwnd, Rectangle bounds, bool showContainer)
    {
        if (_disposed || !IsWindow(hwnd)) return;

        var clamped = ClampBounds(bounds);
        _containerPanel.Bounds = clamped;
        _containerPanel.BringToFront();

        var hostHandle = _containerPanel.Handle;
        var hostStyle = (long)GetWindowLongPtr(hostHandle, GwlStyle);
        SetWindowLongPtr(hostHandle, GwlStyle, (nint)(hostStyle | WsClipChildren));

        var style = (long)GetWindowLongPtr(hwnd, GwlStyle);
        style &= ~(WsCaption | WsThickFrame | WsMinimizeBox | WsMaximizeBox | WsSysMenu | WsPopup);
        style |= WsChild | WsVisible;
        SetWindowLongPtr(hwnd, GwlStyle, (nint)style);

        var exStyle = (long)GetWindowLongPtr(hwnd, GwlExStyle);
        exStyle &= ~(WsExDlgModalFrame | WsExToolWindow | WsExWindowEdge | WsExClientEdge | WsExStaticEdge | WsExAppWindow);
        SetWindowLongPtr(hwnd, GwlExStyle, (nint)exStyle);

        SetParent(hwnd, hostHandle);
        _childHwnd = hwnd;
        _containerPanel.HasEmbeddedChild = true;
        _lastChildSize = Size.Empty;

        SetWindowPos(
            hwnd,
            0,
            0,
            0,
            Math.Max(1, _containerPanel.ClientSize.Width),
            Math.Max(1, _containerPanel.ClientSize.Height),
            SwpFrameChanged | SwpNoZOrder | SwpNoActivate | SwpShowWindow);

        _containerPanel.Visible = showContainer && clamped.Width > 0 && clamped.Height > 0;
        SyncChildToPanel();
    }

    private void ApplyBoundsKeepHidden(Rectangle bounds)
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            var clamped = ClampBounds(bounds);
            if (_containerPanel.Bounds != clamped)
                _containerPanel.Bounds = clamped;
            SyncChildToPanel();
        });
    }

    private void ApplyBoundsAndShow(Rectangle bounds)
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            var clamped = ClampBounds(bounds);
            if (_containerPanel.Bounds != clamped)
                _containerPanel.Bounds = clamped;
            if (clamped.Width > 0 && clamped.Height > 0 && !_containerPanel.Visible)
            {
                _containerPanel.BringToFront();
                _containerPanel.Visible = true;
            }
            SyncChildToPanel();
        });
    }

    private void SyncChildToPanel()
    {
        if (_disposed || _isDetached)
            return;

        ApplyRoundedRegion();
        if (_childHwnd == 0 || !IsWindow(_childHwnd))
            return;

        var width = Math.Max(1, _containerPanel.ClientSize.Width);
        var height = Math.Max(1, _containerPanel.ClientSize.Height);
        var nextSize = new Size(width, height);
        if (_lastChildSize == nextSize)
            return;

        _lastChildSize = nextSize;
        MoveWindow(_childHwnd, 0, 0, width, height, false);
    }

    private void ApplyRoundedRegion()
    {
        if (_containerPanel.IsDisposed || !_containerPanel.IsHandleCreated)
            return;
        var w = _containerPanel.Width;
        var h = _containerPanel.Height;
        if (w <= 0 || h <= 0)
            return;

        var key = (w, h, _ownerForm.DeviceDpi);
        if (_lastRgnKey == key)
            return;
        _lastRgnKey = key;

        var radius = Math.Max(1, (int)Math.Round(10.0 * _ownerForm.DeviceDpi / 96.0));
        var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, radius * 2, radius * 2);
        if (rgn != 0)
        {
            // SetWindowRgn 成功后句柄归系统管理 失败才手动释放
            if (SetWindowRgn(_containerPanel.Handle, rgn, false) == 0)
                DeleteObject(rgn);
        }
    }

    private Rectangle ClampBounds(Rectangle bounds)
    {
        var client = _ownerForm.ClientRectangle;
        var x = Math.Clamp(bounds.X, 0, Math.Max(0, client.Width));
        var y = Math.Clamp(bounds.Y, 0, Math.Max(0, client.Height));
        var maxW = Math.Max(0, client.Width - x);
        var maxH = Math.Max(0, client.Height - y);
        var w = Math.Clamp(bounds.Width, 0, maxW);
        var h = Math.Clamp(bounds.Height, 0, maxH);
        return new Rectangle(x, y, w, h);
    }

    private async Task StopInternalAsync(bool clearWatcher)
    {
        if (clearWatcher)
            DisposeWatcher();

        var proc = _process;
        var standalone = _standaloneProcess;
        var hwnd = _childHwnd;
        var oldShadow = _currentShadowPath;
        _process = null;
        _standaloneProcess = null;
        _childHwnd = 0;
        _isDetached = false;
        _currentShadowPath = "";
        _currentSourceStamp = null;
        if (clearWatcher)
        {
            _currentExePath = "";
            _currentTargetDir = "";
        }
        _lastChildSize = Size.Empty;

        RunOnUiThread(() =>
        {
            if (!_disposed && !_containerPanel.IsDisposed)
            {
                _containerPanel.HasEmbeddedChild = false;
                _containerPanel.Visible = false;
            }
        });

        if (hwnd != 0 && IsWindow(hwnd))
        {
            PostMessage(hwnd, WmAppForceClose, 0, 0);
            PostMessage(hwnd, WmClose, 0, 0);
        }

        await TerminateProcessGracefullyAsync(proc, sendCloseMainWindow: false);
        await TerminateProcessGracefullyAsync(standalone, sendCloseMainWindow: true);
        TryDeleteFile(oldShadow);
    }

    private static async Task TerminateProcessGracefullyAsync(Process? proc, bool sendCloseMainWindow)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                if (sendCloseMainWindow)
                {
                    try { proc.CloseMainWindow(); } catch { }
                }
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
                try
                {
                    await proc.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync();
                }
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private void OnChildProcessExited(Process exited)
    {
        if (_disposed) return;
        RunOnUiThread(() =>
        {
            if (_disposed || _process != exited) return;
            var wasDetached = _isDetached;
            _process = null;
            _childHwnd = 0;
            _isDetached = false;
            _currentSourceStamp = null;
            _lastChildSize = Size.Empty;
            _containerPanel.HasEmbeddedChild = false;
            _containerPanel.Visible = false;
            TryDeleteFile(_currentShadowPath);
            _currentShadowPath = "";
            RaiseState("exited", wasDetached ? "standaloneClosed" : null);
        });
    }

    private void OnStandaloneProcessExited(Process exited)
    {
        if (_disposed) return;
        RunOnUiThread(() =>
        {
            if (_disposed || _standaloneProcess != exited) return;
            _standaloneProcess = null;
            _currentSourceStamp = null;
            TryDeleteFile(_currentShadowPath);
            _currentShadowPath = "";
            RaiseState("exited", "standaloneClosed");
        });
    }

    private void EnsureWatcher(string exePath)
    {
        var dir = Path.GetDirectoryName(exePath);
        var file = Path.GetFileName(exePath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir))
            return;

        lock (_watcherLock)
        {
            if (_watcher != null
                && string.Equals(_watcher.Path, dir, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_watcher.Filter, file, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            DisposeWatcherLocked();

            var watcher = new FileSystemWatcher(dir, file)
            {
                NotifyFilter = NotifyFilters.LastWrite
                               | NotifyFilters.Size
                               | NotifyFilters.FileName
                               | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
            watcher.Changed += (_, _) => ScheduleHotReload();
            watcher.Created += (_, _) => ScheduleHotReload();
            watcher.Renamed += (_, _) => ScheduleHotReload();
            watcher.Deleted += (_, _) => ScheduleHotReload();
            _watcher = watcher;
        }
    }

    private void DisposeWatcher()
    {
        lock (_watcherLock)
            DisposeWatcherLocked();
    }

    private void DisposeWatcherLocked()
    {
        _hotReloadCts?.Cancel();
        _hotReloadCts?.Dispose();
        _hotReloadCts = null;

        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    private void ScheduleHotReload()
    {
        if (_disposed) return;

        CancellationToken token;
        lock (_watcherLock)
        {
            _hotReloadCts?.Cancel();
            _hotReloadCts?.Dispose();
            _hotReloadCts = new CancellationTokenSource();
            token = _hotReloadCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450, token);
                await HandleExternalFileChangeAsync(token);
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    private async Task HandleExternalFileChangeAsync(CancellationToken token)
    {
        if (_disposed || token.IsCancellationRequested) return;

        await _lifecycleLock.WaitAsync(token);
        try
        {
            if (_disposed || token.IsCancellationRequested || string.IsNullOrEmpty(_currentExePath))
                return;

            var exePath = _currentExePath;
            var targetDir = _currentTargetDir;

            if (!File.Exists(exePath))
            {
                await StopInternalAsync(clearWatcher: false);
                RaiseState("missing", null);
                return;
            }

            var newStamp = TryGetFileStamp(exePath);
            if (!newStamp.HasValue || newStamp == _currentSourceStamp)
                return;

            var wasEmbedded = _process is { HasExited: false } && !_isDetached;
            var wasLiveDetached = _process is { HasExited: false } && _isDetached;
            var wasStandalone = _standaloneProcess is { HasExited: false };
            if (!wasEmbedded && !wasLiveDetached && !wasStandalone)
                return;

            var wasVisible = _isHostVisible;
            var bounds = _lastBounds;

            await StopInternalAsync(clearWatcher: false);

            if (wasEmbedded)
            {
                await LaunchEmbeddedCoreAsync(
                    exePath,
                    targetDir,
                    bounds,
                    postUpdateDlls: false,
                    useInstallerSelectDir: false,
                    showContainer: wasVisible,
                    stateOnReady: "reloaded");
            }
            else if (wasLiveDetached)
            {
                await LaunchEmbeddedCoreAsync(
                    exePath,
                    targetDir,
                    bounds,
                    postUpdateDlls: false,
                    useInstallerSelectDir: false,
                    showContainer: false,
                    stateOnReady: "detached");

                if (!_disposed && _childHwnd != 0 && IsWindow(_childHwnd)
                    && await TrySendHostCommandAsync(_childHwnd, WmAppUndock, 0))
                {
                    _isDetached = true;
                    RaiseState("detached", "reloaded");
                }
                else
                {
                    await StopInternalAsync(clearWatcher: false);
                    await LaunchStandaloneCoreAsync(exePath, targetDir, stateMessage: "reloaded");
                }
            }
            else if (wasStandalone)
            {
                await LaunchStandaloneCoreAsync(exePath, targetDir, stateMessage: "reloaded");
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task<(string ShadowPath, (long Length, DateTime LastWriteUtc) Stamp)> PrepareShadowCopyAsync(string sourceExePath)
    {
        Directory.CreateDirectory(_shadowDir);
        CleanupStaleShadowFiles();

        Exception? lastError = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                var info = new FileInfo(sourceExePath);
                if (!info.Exists || info.Length == 0)
                    throw new FileNotFoundException("AppleChuConfig.exe 不存在或为空", sourceExePath);

                var stamp = (info.Length, info.LastWriteTimeUtc);
                var shadowPath = Path.Combine(_shadowDir, $"AppleChuConfig.{DateTime.UtcNow.Ticks}.exe");
                using (var src = new FileStream(sourceExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(shadowPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await src.CopyToAsync(dst);
                }
                return (shadowPath, stamp);
            }
            catch (IOException ex)
            {
                lastError = ex;
                await Task.Delay(150);
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
                await Task.Delay(150);
            }
        }

        throw lastError ?? new IOException($"无法复制 {sourceExePath} 到运行缓存目录");
    }

    private static (long Length, DateTime LastWriteUtc)? TryGetFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch
        {
            return null;
        }
    }

    private void CleanupStaleShadowFiles()
    {
        try
        {
            if (!Directory.Exists(_shadowDir)) return;
            foreach (var file in Directory.EnumerateFiles(_shadowDir, "AppleChuConfig.*.exe"))
            {
                if (string.Equals(file, _currentShadowPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                TryDeleteFile(file);
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static void BringProcessToFront(Process proc)
    {
        try
        {
            proc.Refresh();
            var hwnd = proc.MainWindowHandle;
            if (hwnd == 0)
            {
                var (found, _) = FindMainWindowForProcess((uint)proc.Id);
                hwnd = found;
            }
            if (hwnd != 0 && IsWindow(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
                SetForegroundWindow(hwnd);
            }
        }
        catch { }
    }

    private async Task SettleChildLayoutAsync(nint hwnd, Process process)
    {
        foreach (var delayMs in new[] { 120, 350 })
        {
            await Task.Delay(delayMs);
            if (_disposed || _process != process || _childHwnd != hwnd || !IsWindow(hwnd))
                return;
            RunOnUiThread(SyncChildToPanel);
        }
    }

    private async Task<(nint Hwnd, bool AlreadyEmbedded)> WaitForEmbeddedOrTopLevelWindowAsync(
        Process process,
        nint hostHandle,
        TimeSpan timeout)
    {
        var pid = (uint)process.Id;
        var tcs = new TaskCompletionSource<(nint, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        nint hook = 0;
        nint preHiddenHwnd = 0;

        WinEventDelegate callback = (_, eventType, hwnd, idObject, idChild, _, _) =>
        {
            if (idObject != ObjidWindow || idChild != 0 || hwnd == 0)
                return;

            var child = FindChildWindowInHost(hostHandle, pid);
            if (child != 0)
            {
                tcs.TrySetResult((child, true));
                return;
            }

            if (!IsTargetMainWindow(hwnd, pid))
                return;

            if (eventType == EventObjectCreate)
            {
                if (preHiddenHwnd != hwnd)
                {
                    PreHideBeforeShow(hwnd);
                    preHiddenHwnd = hwnd;
                }
            }
            else if (eventType == EventObjectShow)
            {
                if (preHiddenHwnd != hwnd)
                {
                    PreHideBeforeShow(hwnd);
                    preHiddenHwnd = hwnd;
                }
                tcs.TrySetResult((hwnd, false));
            }
        };

        var callbackHandle = GCHandle.Alloc(callback);
        try
        {
            RunOnUiThread(() =>
            {
                if (_disposed) return;
                hook = SetWinEventHook(
                    EventObjectCreate,
                    EventObjectShow,
                    0,
                    callback,
                    pid,
                    0,
                    WineventOutOfContext);
            });

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (tcs.Task.IsCompleted)
                    return await tcs.Task;
                if (process.HasExited)
                    return (0, false);

                var child = FindChildWindowInHost(hostHandle, pid);
                if (child != 0)
                    return (child, true);

                var (candidate, visible) = FindMainWindowForProcess(pid);
                if (candidate != 0)
                {
                    if (preHiddenHwnd != candidate)
                    {
                        PreHideBeforeShow(candidate);
                        preHiddenHwnd = candidate;
                    }
                    if (visible)
                        return (candidate, false);
                }

                await Task.Delay(8);
            }

            return tcs.Task.IsCompleted ? await tcs.Task : (0, false);
        }
        finally
        {
            var hookToRemove = hook;
            if (hookToRemove != 0)
                RunOnUiThread(() => UnhookWinEvent(hookToRemove));
            callbackHandle.Free();
        }
    }

    private static bool IsTargetMainWindow(nint hwnd, uint pid)
    {
        if (GetWindow(hwnd, 4 /* GW_OWNER */) != 0)
            return false;

        GetWindowThreadProcessId(hwnd, out var windowPid);
        if (windowPid != pid)
            return false;

        if (GetWindowTextLengthW(hwnd) <= 0)
            return false;

        var classBuf = new StringBuilder(64);
        if (GetClassNameW(hwnd, classBuf, classBuf.Capacity) > 0)
        {
            var cls = classBuf.ToString();
            if (cls is "Winit Thread Event Target" or "NVOpenGLPbuffer" or "IME" or "MSCTFIME UI")
                return false;
        }

        if (!GetWindowRect(hwnd, out var rect))
            return false;
        return rect.Right - rect.Left >= 200 && rect.Bottom - rect.Top >= 200;
    }

    private static void PreHideBeforeShow(nint hwnd)
    {
        var exStyle = (long)GetWindowLongPtr(hwnd, GwlExStyle);
        exStyle &= ~WsExAppWindow;
        exStyle |= WsExToolWindow;
        SetWindowLongPtr(hwnd, GwlExStyle, (nint)exStyle);
        SetWindowPos(hwnd, 0, -32000, -32000, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private static (nint Hwnd, bool Visible) FindMainWindowForProcess(uint pid)
    {
        nint found = 0;
        var foundVisible = false;

        EnumWindows((hwnd, _) =>
        {
            if (!IsTargetMainWindow(hwnd, pid))
                return true;

            found = hwnd;
            foundVisible = IsWindowVisible(hwnd);
            return false;
        }, 0);

        return (found, foundVisible);
    }

    private void WriteThemeFileSafe(string spec)
    {
        try
        {
            var dir = Path.GetDirectoryName(_themeFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_themeFilePath, spec);
        }
        catch { }
    }

    private sealed class EmbeddedHostPanel : Panel
    {
        internal bool HasEmbeddedChild;
        public event Action? ReembedRequested;

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (HasEmbeddedChild)
                return;
            base.OnPaintBackground(e);
        }

        protected override void WndProc(ref Message m)
        {
            if ((uint)m.Msg == WmAppReembedRequest)
            {
                ReembedRequested?.Invoke();
                return;
            }
            base.WndProc(ref m);
        }
    }

    private static nint CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(0, null);
        if (job == 0)
            return 0;

        var info = new JobObjectExtendedLimitInformationStruct
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };
        var size = Marshal.SizeOf<JobObjectExtendedLimitInformationStruct>();
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)size))
        {
            CloseHandle(job);
            return 0;
        }
        return job;
    }

    private static void TryTerminateProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            process.Dispose();
        }
    }

    private void RaiseState(string state, string? message)
    {
        StateChanged?.Invoke(state, message);
    }

    private void RunOnUiThread(Action action)
    {
        if (_ownerForm.IsDisposed || !_ownerForm.IsHandleCreated)
            return;

        if (_ownerForm.InvokeRequired)
            _ownerForm.BeginInvoke(action);
        else
            action();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformationStruct
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint hWndParent, EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hWnd, nint hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern nint SetParent(nint hWndChild, nint hWndNewParent);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(nint hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeoutW(
        nint hWnd,
        uint msg,
        nint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nint lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(
        nint hJob,
        int infoClass,
        ref JobObjectExtendedLimitInformationStruct lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint hObject);
}
