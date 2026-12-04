using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GameCrossSave;

public interface IUiHost
{
    string? PickFolder(string initialPath);
    string? PickFile(string initialPath);
    string? PickImage(string initialPath);
    void RequestClose();
}

public sealed class MainWindow : Form, IUiHost
{
    private readonly int _port;
    private readonly Action _onFallbackToBrowser;
    private readonly Action _onExitRequested;
    private readonly WebView2 _webView;
    private readonly Icon _appIcon;

    public bool FallbackTriggered { get; private set; }

    public MainWindow(string deviceName, int port, Action onFallbackToBrowser, Action onExitRequested)
    {
        _port = port;
        _onFallbackToBrowser = onFallbackToBrowser;
        _onExitRequested = onExitRequested;

        _appIcon = CreateAppIcon();
        Icon = _appIcon;
        Text = "GameCrossSave";
        BackColor = Color.FromArgb(11, 17, 32);
        Size = new Size(1160, 780);
        MinimumSize = new Size(860, 560);
        StartPosition = FormStartPosition.CenterScreen;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(11, 17, 32)
        };
        Controls.Add(_webView);

        Shown += OnWindowShownAsync;
    }

    private async void OnWindowShownAsync(object? sender, EventArgs e)
    {
        try
        {
            var userDataFolder = Path.Combine(Path.GetTempPath(), "GameCrossSave_WebView2");
            Directory.CreateDirectory(userDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await _webView.EnsureCoreWebView2Async(env);

            if (_webView.CoreWebView2 is not null)
            {
                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
                _webView.CoreWebView2.NewWindowRequested += (_, args) =>
                {
                    if (!string.IsNullOrWhiteSpace(args.Uri) &&
                        Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                        !uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                        !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                    {
                        args.Handled = true;
                        OpenUrl(args.Uri);
                    }
                };
            }

            _webView.Source = new Uri($"http://127.0.0.1:{_port}/");
        }
        catch
        {
            if (IsDisposed)
            {
                return;
            }

            FallbackTriggered = true;
            _onFallbackToBrowser();
            Close();
        }
    }

    public string? PickFolder(string initialPath)
    {
        string? selected = null;
        RunOnStaThread(() =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择游戏存档目录",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };
            if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
            {
                dlg.InitialDirectory = initialPath;
            }

            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                selected = dlg.SelectedPath;
            }
        });
        return selected;
    }

    public string? PickFile(string initialPath)
    {
        string? selected = null;
        RunOnStaThread(() =>
        {
            using var dlg = new OpenFileDialog
            {
                Title = "选择单个游戏存档文件",
                CheckFileExists = true,
                Multiselect = false
            };
            if (!string.IsNullOrWhiteSpace(initialPath))
            {
                var dir = Directory.Exists(initialPath) ? initialPath : Path.GetDirectoryName(initialPath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    dlg.InitialDirectory = dir;
                }
            }

            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                selected = dlg.FileName;
            }
        });
        return selected;
    }

    public string? PickImage(string initialPath)
    {
        string? selected = null;
        RunOnStaThread(() =>
        {
            using var dlg = new OpenFileDialog
            {
                Title = "选择游戏封面图片",
                Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (!string.IsNullOrWhiteSpace(initialPath))
            {
                var dir = Directory.Exists(initialPath) ? initialPath : Path.GetDirectoryName(initialPath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    dlg.InitialDirectory = dir;
                }
            }

            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                selected = dlg.FileName;
            }
        });
        return selected;
    }

    public void BringToFrontSafe()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed)
                {
                    return;
                }

                if (WindowState == FormWindowState.Minimized)
                {
                    WindowState = FormWindowState.Normal;
                }

                Show();
                BringToFront();
                Activate();
            });
        }
        catch
        {
        }
    }

    public void RequestClose()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed)
                {
                    Close();
                }
            });
        }
        catch
        {
        }
    }

    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try
        {
            _webView.Dispose();
        }
        catch
        {
        }

        try
        {
            _appIcon.Dispose();
        }
        catch
        {
        }

        base.OnFormClosed(e);

        if (!FallbackTriggered)
        {
            _onExitRequested();
        }
    }

    private void RunOnStaThread(Action action)
    {
        if (InvokeRequired)
        {
            Invoke(action);
        }
        else
        {
            action();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static Icon CreateAppIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
            if (resName is not null)
            {
                using var stream = asm.GetManifestResourceStream(resName);
                if (stream is not null)
                {
                    return new Icon(stream);
                }
            }
        }
        catch
        {
        }

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new LinearGradientBrush(
            new Rectangle(1, 1, 30, 30),
            Color.FromArgb(37, 99, 235),
            Color.FromArgb(14, 165, 233),
            LinearGradientMode.ForwardDiagonal);

        using var path = RoundedRect(new Rectangle(1, 1, 30, 30), 7);
        g.FillPath(bgBrush, path);

        using var pen = new Pen(Color.White, 2.4f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawArc(pen, 7, 7, 18, 18, 200, 130);
        g.DrawArc(pen, 7, 7, 18, 18, 20, 130);
        g.DrawLine(pen, 21, 9, 24, 11);
        g.DrawLine(pen, 24, 11, 20, 13);
        g.DrawLine(pen, 11, 23, 8, 21);
        g.DrawLine(pen, 8, 21, 12, 19);

        var hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
