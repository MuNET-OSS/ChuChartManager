using System.Diagnostics;
using System.Text.Json;
using ChuChartManager.Services;
using Microsoft.Web.WebView2.Core;

namespace ChuChartManager;

public class Browser : Form
{
    private readonly Microsoft.Web.WebView2.WinForms.WebView2 _webView;
    private readonly AppleChuGuiHost _appleChuGuiHost;
    private Uri? _loopbackUrl;

    public Browser()
    {
        Text = "ChuChartManager";
        Width = 2000;
        Height = 1253;
        StartPosition = FormStartPosition.CenterScreen;

        var iconPath = Path.Combine(AppContext.BaseDirectory, "icon.ico");
        if (File.Exists(iconPath))
            Icon = new Icon(iconPath);

        _webView = new Microsoft.Web.WebView2.WinForms.WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Transparent
        };
        _webView.Source = new Uri("https://ccm.invalid/index.html");
        _webView.CoreWebView2InitializationCompleted += OnCoreWebView2InitializationCompleted;
        Controls.Add(_webView);

        _appleChuGuiHost = new AppleChuGuiHost(this);
        _appleChuGuiHost.StateChanged += OnAppleChuGuiStateChanged;
    }

    public Task StopAppleChuGuiAsync() => _appleChuGuiHost.StopAsync();

    private void OnCoreWebView2InitializationCompleted(object? sender, CoreWebView2InitializationCompletedEventArgs e)
    {
        if (!e.IsSuccess) return;

        WebViewHelper.SetupCoreWebView2(_webView.CoreWebView2, _loopbackUrl);
        WebViewHelper.HookWindowTheme(_webView.CoreWebView2, this);
        _webView.CoreWebView2.PermissionRequested += WebViewHelper.OnPermissionRequested;
        _webView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
        _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // 建窗时先按上次记下的主题上色，前端加载完再校正
        TitleBarTheme.ApplySaved(this);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (new Uri(e.Uri).Host != "ccm.invalid")
        {
            e.Handled = true;
            Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true });
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var message = e.WebMessageAsJson;
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;

            if (type == "setZoom")
            {
                var value = root.GetProperty("value").GetInt32();
                var dpiScale = DeviceDpi / 96.0;
                _webView.ZoomFactor = value > 0 ? value / 100.0 / dpiScale : 1.0;
            }
            else if (type == "setTheme")
            {
                HandleSetThemeMessage(root);
            }
            else if (type == "applechuGui")
            {
                HandleAppleChuGuiMessage(root);
            }
        }
        catch { }
    }

    private void HandleSetThemeMessage(JsonElement root)
    {
        var dark = root.TryGetProperty("dark", out var d) && d.GetBoolean();
        static string Str(JsonElement r, string name) =>
            r.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString() ?? ""
                : "";

        var bg = Str(root, "bg");
        var surface = Str(root, "surface");
        var surface2 = Str(root, "surface2");
        var hover = Str(root, "hover");
        var active = Str(root, "active");
        var fg = Str(root, "fg");
        var textDim = Str(root, "textDim");
        var line = Str(root, "line");
        var lineStrong = Str(root, "lineStrong");
        var accent = Str(root, "accent");
        var accentHover = Str(root, "accentHover");
        var accentFg = Str(root, "accentFg");
        var accentSoft = Str(root, "accentSoft");

        var spec = string.Join(';', new[]
        {
            $"dark={(dark ? "1" : "0")}",
            $"bg={bg}",
            $"surface={surface}",
            $"surface2={surface2}",
            $"hover={hover}",
            $"active={active}",
            $"line={line}",
            $"lineStrong={lineStrong}",
            $"accent={accent}",
            $"accentHover={accentHover}",
            $"accentFg={accentFg}",
            $"accentSoft={accentSoft}",
            $"text={fg}",
            $"textDim={textDim}",
        });

        Color? surfaceColor = null;
        var panelHex = !string.IsNullOrEmpty(bg) ? bg : surface;
        if (!string.IsNullOrEmpty(panelHex))
        {
            try
            {
                surfaceColor = ColorTranslator.FromHtml(panelHex);
            }
            catch { }
        }

        _appleChuGuiHost.UpdateTheme(spec, surfaceColor);
    }

    private void HandleAppleChuGuiMessage(JsonElement root)
    {
        var action = root.TryGetProperty("action", out var actionProp) ? actionProp.GetString() : null;
        if (string.IsNullOrEmpty(action)) return;

        switch (action)
        {
            case "embed":
            {
                var exePath = root.TryGetProperty("exePath", out var p) ? p.GetString() ?? "" : "";
                var targetDir = root.TryGetProperty("targetDir", out var d) ? d.GetString() ?? "" : "";
                var postUpdateDlls = root.TryGetProperty("postUpdateDlls", out var pu) && pu.GetBoolean();
                var useInstallerSelectDir = root.TryGetProperty("useInstallerSelectDir", out var sel) && sel.GetBoolean();
                var preserveStandalone = root.TryGetProperty("preserveStandalone", out var ps) && ps.GetBoolean();
                var bounds = ParseBounds(root);
                _ = _appleChuGuiHost.EmbedAsync(exePath, targetDir, bounds, postUpdateDlls, useInstallerSelectDir, preserveStandalone);
                break;
            }
            case "resize":
            {
                var bounds = ParseBounds(root);
                var show = root.TryGetProperty("show", out var s) && s.GetBoolean();
                _appleChuGuiHost.UpdateBounds(bounds, show);
                break;
            }
            case "hide":
                _appleChuGuiHost.Hide();
                break;
            case "stop":
                _ = _appleChuGuiHost.StopAsync();
                break;
            case "openStandalone":
            {
                var exePath = root.TryGetProperty("exePath", out var p) ? p.GetString() ?? "" : "";
                var targetDir = root.TryGetProperty("targetDir", out var d) ? d.GetString() ?? "" : "";
                _ = _appleChuGuiHost.OpenStandaloneAsync(exePath, targetDir);
                break;
            }
        }
    }

    private static Rectangle ParseBounds(JsonElement root)
    {
        if (!root.TryGetProperty("bounds", out var b) || b.ValueKind != JsonValueKind.Object)
            return Rectangle.Empty;

        var x = b.TryGetProperty("x", out var xp) ? (int)Math.Round(xp.GetDouble()) : 0;
        var y = b.TryGetProperty("y", out var yp) ? (int)Math.Round(yp.GetDouble()) : 0;
        var w = b.TryGetProperty("width", out var wp) ? (int)Math.Round(wp.GetDouble()) : 0;
        var h = b.TryGetProperty("height", out var hp) ? (int)Math.Round(hp.GetDouble()) : 0;
        return new Rectangle(x, y, Math.Max(0, w), Math.Max(0, h));
    }

    private void OnAppleChuGuiStateChanged(string state, string? message)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            if (IsDisposed || _webView.CoreWebView2 == null) return;
            var payload = JsonSerializer.Serialize(new
            {
                type = "applechuGuiState",
                state,
                message,
            });
            try
            {
                _webView.CoreWebView2.PostWebMessageAsJson(payload);
            }
            catch { }
        });
    }

    public async void InjectBackendUrl(string url)
    {
        _loopbackUrl = new Uri(url);
        Text = $"ChuChartManager ({StaticSettings.GamePath})";
        await _webView.EnsureCoreWebView2Async();
        await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync($"globalThis.backendUrl = `{url}`");
        await _webView.CoreWebView2.ExecuteScriptAsync($"globalThis.backendUrl = `{url}`");
        _webView.CoreWebView2.PostWebMessageAsString(url);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _appleChuGuiHost.StateChanged -= OnAppleChuGuiStateChanged;
        _appleChuGuiHost.Dispose();
        _webView.Dispose();
        base.OnFormClosed(e);
        AppMain.BrowserWin = null;
        AppMain.CheckShouldExit();
    }
}
