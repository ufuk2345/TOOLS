using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Tesseract;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Path = System.IO.Path;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace TOOLS;

public partial class MainWindow : Window
{
    private sealed record TrayWindowItem(IntPtr Handle, string Title);

    private NotifyIcon? trayIcon;
    private ToolStripMenuItem? trayWindowsMenu;
    private bool allowExit = false;
    private readonly List<TrayWindowItem> hiddenTrayWindows = new();
    private static bool nativeDllsPrepared = false;
    private static readonly object nativeLock = new();

    private const string EmbeddedVpnResourceUri = "pack://application:,,,/Assets/Hide.me-Setup-4.3.2.exe";
    private const string EmbeddedAppIconUri = "pack://application:,,,/Assets/TOOLS.ico";
    private const string EmbeddedEngTrainedDataUri = "pack://application:,,,/tessdata/eng.traineddata";
    private const string EmbeddedTurTrainedDataUri = "pack://application:,,,/tessdata/tur.traineddata";

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public MainWindow()
    {
        InitializeComponent();

        SetupTrayIcon();
        Closing += MainWindow_Closing;
    }

    private static void EnsureEmbeddedNativeDllsLoaded()
    {
        lock (nativeLock)
        {
            if (nativeDllsPrepared)
            {
                return;
            }

            string archPrefix = Environment.Is64BitProcess ? "NativeDll_x64_" : "NativeDll_x86_";
            string targetDir = Path.Combine(Path.GetTempPath(), "TOOLS_Native", Environment.Is64BitProcess ? "x64" : "x86");
            Directory.CreateDirectory(targetDir);

            var assembly = Assembly.GetExecutingAssembly();
            foreach (string resName in assembly.GetManifestResourceNames())
            {
                if (!resName.StartsWith(archPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string fileName = resName[archPrefix.Length..];
                string outPath = Path.Combine(targetDir, fileName);

                using var stream = assembly.GetManifestResourceStream(resName);
                if (stream == null)
                {
                    continue;
                }

                using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                stream.CopyTo(fs);
            }

            SetDllDirectory(targetDir);

            foreach (string dllPath in Directory.GetFiles(targetDir, "*.dll"))
            {
                LoadLibrary(dllPath);
            }

            nativeDllsPrepared = true;
        }
    }

    private static Icon LoadTrayIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri(EmbeddedAppIconUri, UriKind.Absolute));
            if (streamInfo != null)
            {
                return new Icon(streamInfo.Stream);
            }
        }
        catch
        {
            // Kaynak okunamazsa varsayılan simgeye düş
        }

        string fallbackPath = Path.Combine(AppContext.BaseDirectory, "Assets", "TOOLS.ico");
        if (File.Exists(fallbackPath))
        {
            return new Icon(fallbackPath);
        }

        return SystemIcons.Application;
    }

    private void SetupTrayIcon()
    {
        trayIcon = new NotifyIcon
        {
            Text = "TOOLS",
            Icon = LoadTrayIcon(),
            Visible = true
        };

        var contextMenu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("TOOLS'u Aç");
        openItem.Click += (s, e) => ShowWindow();

        trayWindowsMenu = new ToolStripMenuItem("Tepsideki Pencereler (0)")
        {
            Enabled = false
        };

        var exitItem = new ToolStripMenuItem("Tamamen Çıkış");
        exitItem.Click += (s, e) => ExitApplication();

        contextMenu.Items.Add(openItem);
        contextMenu.Items.Add(trayWindowsMenu);
        contextMenu.Items.Add(new ToolStripSeparator());
        contextMenu.Items.Add(exitItem);

        contextMenu.Opening += (_, _) => RefreshTrayWindowsMenu();

        trayIcon.ContextMenuStrip = contextMenu;
        trayIcon.DoubleClick += (s, e) => ShowWindow();
    }

    private void RefreshTrayWindowsMenu()
    {
        if (trayWindowsMenu == null)
        {
            return;
        }

        trayWindowsMenu.DropDownItems.Clear();

        for (int i = hiddenTrayWindows.Count - 1; i >= 0; i--)
        {
            if (!IsWindow(hiddenTrayWindows[i].Handle))
            {
                hiddenTrayWindows.RemoveAt(i);
            }
        }

        trayWindowsMenu.Text = $"Tepsideki Pencereler ({hiddenTrayWindows.Count})";

        if (hiddenTrayWindows.Count == 0)
        {
            trayWindowsMenu.Enabled = false;
            return;
        }

        trayWindowsMenu.Enabled = true;

        foreach (var item in hiddenTrayWindows)
        {
            string label = string.IsNullOrWhiteSpace(item.Title) ? $"Pencere ({item.Handle})" : item.Title;
            if (label.Length > 45)
            {
                label = label[..45] + "...";
            }

            var restoreItem = new ToolStripMenuItem(label);
            IntPtr targetHandle = item.Handle;
            restoreItem.Click += (_, _) => RestoreWindowFromTray(targetHandle);
            trayWindowsMenu.DropDownItems.Add(restoreItem);
        }

        trayWindowsMenu.DropDownItems.Add(new ToolStripSeparator());
        var restoreAllItem = new ToolStripMenuItem("Tümünü Görev Çubuğuna Al");
        restoreAllItem.Click += (_, _) => RestoreAllWindowsFromTray();
        trayWindowsMenu.DropDownItems.Add(restoreAllItem);
    }

    private void RestoreWindowFromTray(IntPtr hWnd)
    {
        if (!IsWindow(hWnd))
        {
            hiddenTrayWindows.RemoveAll(w => w.Handle == hWnd);
            SetStatus("Pencere artık açık değil");
            return;
        }

        ShowWindowAsync(hWnd, SW_SHOW);
        SetForegroundWindow(hWnd);
        hiddenTrayWindows.RemoveAll(w => w.Handle == hWnd);
        SetStatus("Pencere görev çubuğuna geri alındı");
    }

    private void RestoreAllWindowsFromTray()
    {
        foreach (var item in hiddenTrayWindows.ToArray())
        {
            if (IsWindow(item.Handle))
            {
                ShowWindowAsync(item.Handle, SW_SHOW);
            }
        }

        hiddenTrayWindows.Clear();
        SetStatus("Tüm tepsi pencereleri geri alındı");
    }

    private static string GetWindowTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        int len = GetWindowText(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private async Task MoveActiveWindowToTrayAsync()
    {
        IntPtr selfHandle = new WindowInteropHelper(this).Handle;
        IntPtr shellHandle = GetShellWindow();
        uint currentPid = (uint)Environment.ProcessId;

        for (int remaining = 3; remaining > 0; remaining--)
        {
            SetStatus($"Tepsiye inecek pencereye tıkla ({remaining} sn içinde)...");
            await Task.Delay(1000);
        }

        IntPtr targetHandle = GetForegroundWindow();
        if (targetHandle == IntPtr.Zero || targetHandle == selfHandle || targetHandle == shellHandle || !IsWindowVisible(targetHandle))
        {
            SetStatus("Tepsiye taşınacak pencere bulunamadı");
            System.Windows.MessageBox.Show(
                "Butona bastıktan sonra 3 saniye içinde görev çubuğundan kaldırmak istediğin pencereye tıklayıp öne getir.",
                "Tepsiye Taşı",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        GetWindowThreadProcessId(targetHandle, out uint targetPid);
        if (targetPid == currentPid)
        {
            SetStatus("TOOLS penceresi seçildi, başka pencere seç");
            return;
        }

        string title = GetWindowTitle(targetHandle);
        ShowWindowAsync(targetHandle, SW_HIDE);

        hiddenTrayWindows.RemoveAll(w => w.Handle == targetHandle);
        hiddenTrayWindows.Insert(0, new TrayWindowItem(targetHandle, title));

        string display = string.IsNullOrWhiteSpace(title) ? "Pencere" : title;
        if (display.Length > 28)
        {
            display = display[..28] + "...";
        }

        SetStatus($"Tepsiye alındı: {display}");
    }

    private async void MinimizeToTrayCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            await MoveActiveWindowToTrayAsync();
        }
    }

    private void ShowWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!allowExit)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        RestoreAllWindowsFromTray();

        if (trayIcon != null)
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
            trayIcon = null;
        }
    }

    private void ExitApplication()
    {
        allowExit = true;
        RestoreAllWindowsFromTray();
        if (trayIcon != null)
        {
            trayIcon.Visible = false;
        }
        System.Windows.Application.Current.Shutdown();
    }

    private void SetStatus(string message)
    {
        StatusTextBlock.Text = message;
    }

    private async void OcrCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            await RunScreenRegionOcrAsync();
        }
    }

    private static void ExtractResourceIfMissing(string resourceUri, string targetPath)
    {
        if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
        {
            return;
        }

        var streamInfo = System.Windows.Application.GetResourceStream(new Uri(resourceUri, UriKind.Absolute))
            ?? throw new FileNotFoundException($"Gömülü kaynak bulunamadı: {resourceUri}");

        using var input = streamInfo.Stream;
        using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static (string TessdataDir, string LanguageSpec) EnsureTessdataExtracted()
    {
        string baseTempDir = Path.Combine(Path.GetTempPath(), "TOOLS_Tessdata");
        string tessdataDir = Path.Combine(baseTempDir, "tessdata");
        string engPath = Path.Combine(tessdataDir, "eng.traineddata");
        string turPath = Path.Combine(tessdataDir, "tur.traineddata");

        Directory.CreateDirectory(tessdataDir);
        ExtractResourceIfMissing(EmbeddedEngTrainedDataUri, engPath);

        bool hasTur = false;
        try
        {
            ExtractResourceIfMissing(EmbeddedTurTrainedDataUri, turPath);
            hasTur = File.Exists(turPath) && new FileInfo(turPath).Length > 0;
        }
        catch
        {
            hasTur = false;
        }

        string langSpec = hasTur ? "eng+tur" : "eng";
        return (tessdataDir, langSpec);
    }

    private async Task RunScreenRegionOcrAsync()
    {
        bool wasVisible = IsVisible;
        if (wasVisible)
        {
            Hide();
            await Task.Delay(180);
        }

        try
        {
            Int32Rect? selectedRect = RegionSelectionWindow.SelectRegion();
            if (selectedRect == null || selectedRect.Value.Width < 5 || selectedRect.Value.Height < 5)
            {
                SetStatus("OCR seçimi iptal edildi");
                return;
            }

            Int32Rect rect = selectedRect.Value;
            using Bitmap croppedBitmap = CaptureScreenRegion(rect);
            string extractedText = await Task.Run(() => RecognizeTextWithTesseract(croppedBitmap));

            if (string.IsNullOrWhiteSpace(extractedText))
            {
                SetStatus("Seçili alanda yazı bulunamadı");
                System.Windows.MessageBox.Show(
                    "Seçilen bölgede okunabilir yazı algılanamadı.",
                    "Alan Seç OCR",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            System.Windows.Clipboard.SetText(extractedText);
            SetStatus("OCR metni panoya kopyalandı");
            ShowOcrResultWindow(extractedText);
        }
        catch (Exception ex)
        {
            SetStatus("OCR hatası");
            System.Windows.MessageBox.Show(
                $"OCR işlemi sırasında hata oluştu:\n{ex.Message}",
                "Alan Seç OCR",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            if (wasVisible)
            {
                ShowWindow();
            }
        }
    }

    private static bool IsDarkImage(Bitmap bmp)
    {
        double luminanceSum = 0;
        int samples = 0;
        int stepX = Math.Max(1, bmp.Width / 40);
        int stepY = Math.Max(1, bmp.Height / 40);

        for (int y = 0; y < bmp.Height; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                System.Drawing.Color c = bmp.GetPixel(x, y);
                double lum = (0.299 * c.R) + (0.587 * c.G) + (0.114 * c.B);
                luminanceSum += lum;
                samples++;
            }
        }

        return samples > 0 && (luminanceSum / samples) < 128.0;
    }

    private static Bitmap InvertBitmap(Bitmap src)
    {
        Bitmap inverted = new Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(inverted);

        ColorMatrix invertMatrix = new ColorMatrix(new float[][]
        {
            new float[] { -1f,  0f,  0f, 0f, 0f },
            new float[] {  0f, -1f,  0f, 0f, 0f },
            new float[] {  0f,  0f, -1f, 0f, 0f },
            new float[] {  0f,  0f,  0f, 1f, 0f },
            new float[] {  1f,  1f,  1f, 0f, 1f }
        });

        using ImageAttributes attributes = new ImageAttributes();
        attributes.SetColorMatrix(invertMatrix);

        g.DrawImage(
            src,
            new System.Drawing.Rectangle(0, 0, inverted.Width, inverted.Height),
            0,
            0,
            src.Width,
            src.Height,
            GraphicsUnit.Pixel,
            attributes);

        return inverted;
    }

    private static Bitmap CaptureScreenRegion(Int32Rect rect)
    {
        int width = Math.Max(1, rect.Width);
        int height = Math.Max(1, rect.Height);
        using Bitmap raw = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(raw))
        {
            g.CopyFromScreen(rect.X, rect.Y, 0, 0, new System.Drawing.Size(width, height), CopyPixelOperation.SourceCopy);
        }

        int scale = 4;
        Bitmap upscaled = new Bitmap(width * scale, height * scale, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics ug = Graphics.FromImage(upscaled))
        {
            ug.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            ug.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            ug.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            ug.DrawImage(raw, new System.Drawing.Rectangle(0, 0, upscaled.Width, upscaled.Height));
        }

        Bitmap working = IsDarkImage(upscaled) ? InvertBitmap(upscaled) : (Bitmap)upscaled.Clone();
        upscaled.Dispose();

        Bitmap processed = new Bitmap(working.Width, working.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics pg = Graphics.FromImage(processed);

        float contrast = 1.25f;
        float translate = 0.5f * (1.0f - contrast);
        ColorMatrix contrastGrayMatrix = new ColorMatrix(new float[][]
        {
            new float[] { 0.299f * contrast, 0.299f * contrast, 0.299f * contrast, 0f, 0f },
            new float[] { 0.587f * contrast, 0.587f * contrast, 0.587f * contrast, 0f, 0f },
            new float[] { 0.114f * contrast, 0.114f * contrast, 0.114f * contrast, 0f, 0f },
            new float[] { 0f,                  0f,                  0f,                  1f, 0f },
            new float[] { translate,           translate,           translate,           0f, 1f }
        });

        using ImageAttributes attrs = new ImageAttributes();
        attrs.SetColorMatrix(contrastGrayMatrix);
        pg.DrawImage(
            working,
            new System.Drawing.Rectangle(0, 0, processed.Width, processed.Height),
            0,
            0,
            working.Width,
            working.Height,
            GraphicsUnit.Pixel,
            attrs);

        working.Dispose();
        return processed;
    }

    private static string CleanOcrText(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        string cleaned = rawText
            .Replace("\r\n", "\n")
            .Replace("WritelLine", "WriteLine")
            .Replace("WriteLIne", "WriteLine")
            .Replace("Writeline", "WriteLine")
            .Replace("0Ogrenci", "Öğrenci")
            .Replace("“", "\"")
            .Replace("”", "\"")
            .Replace("™", "\"");

        var lines = cleaned.Split('\n');
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            string trimmed = line.TrimEnd();
            if (trimmed.Trim().Length > 0)
            {
                sb.AppendLine(trimmed);
            }
        }

        return sb.ToString().Trim();
    }

    private static string RecognizeTextWithTesseract(Bitmap bitmap)
    {
        EnsureEmbeddedNativeDllsLoaded();

        string baseTempDir = Path.Combine(Path.GetTempPath(), "TOOLS_Tessdata");
        if (Directory.Exists(baseTempDir))
        {
            try { Directory.Delete(baseTempDir, true); } catch { }
        }

        var (tessdataDir, langSpec) = EnsureTessdataExtracted();

        using MemoryStream ms = new MemoryStream();
        bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        byte[] pngBytes = ms.ToArray();

        using var engine = new TesseractEngine(tessdataDir, langSpec, EngineMode.LstmOnly);
        engine.DefaultPageSegMode = PageSegMode.SingleBlock;
        engine.SetVariable("preserve_interword_spaces", "1");
        using var pix = Pix.LoadFromMemory(pngBytes);
        using var page = engine.Process(pix);
        return CleanOcrText(page.GetText() ?? string.Empty);
    }

    private void ShowOcrResultWindow(string text)
    {
        Window resultWindow = new Window
        {
            Title = "OCR Metin Sonucu (Panoya Kopyalandı)",
            Width = 540,
            Height = 340,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Color.FromRgb(13, 17, 27)),
            Foreground = new SolidColorBrush(Color.FromRgb(232, 237, 247))
        };

        Grid grid = new Grid { Margin = new Thickness(14) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        System.Windows.Controls.TextBox textBox = new System.Windows.Controls.TextBox
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(23, 31, 48)),
            Foreground = new SolidColorBrush(Color.FromRgb(232, 237, 247)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(38, 50, 73)),
            Padding = new Thickness(10),
            FontSize = 13
        };
        Grid.SetRow(textBox, 0);

        StackPanel buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };

        System.Windows.Controls.Button copyBtn = new System.Windows.Controls.Button
        {
            Content = "Tekrar Kopyala",
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromRgb(52, 123, 238)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        copyBtn.Click += (_, _) =>
        {
            System.Windows.Clipboard.SetText(textBox.Text);
            SetStatus("Metin panoya kopyalandı");
        };

        System.Windows.Controls.Button closeBtn = new System.Windows.Controls.Button
        {
            Content = "Kapat",
            Padding = new Thickness(14, 6, 14, 6),
            Background = new SolidColorBrush(Color.FromRgb(32, 44, 66)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        closeBtn.Click += (_, _) => resultWindow.Close();

        buttons.Children.Add(copyBtn);
        buttons.Children.Add(closeBtn);
        Grid.SetRow(buttons, 1);

        grid.Children.Add(textBox);
        grid.Children.Add(buttons);
        resultWindow.Content = grid;
        resultWindow.ShowDialog();
    }

    private void VpnCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            RunEmbeddedVpnInstaller();
        }
    }

    private void RunEmbeddedVpnInstaller()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri(EmbeddedVpnResourceUri, UriKind.Absolute));
            if (streamInfo == null)
            {
                System.Windows.MessageBox.Show(
                    "Gömülü Hide.me kurulum dosyası bulunamadı.",
                    "TOOLS",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            string extractDir = Path.Combine(Path.GetTempPath(), "TOOLS_Installer");
            Directory.CreateDirectory(extractDir);
            string targetExe = Path.Combine(extractDir, "Hide.me-Setup-4.3.2.exe");

            using (var inputStream = streamInfo.Stream)
            using (var outputStream = new FileStream(targetExe, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                inputStream.CopyTo(outputStream);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = targetExe,
                UseShellExecute = true
            });

            SetStatus("Hide.me kurulumu başlatıldı");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"VPN kurulumu başlatılırken hata oluştu:\n{ex.Message}",
                "TOOLS",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void PhpCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            CreatePhpProject();
        }
    }

    private void CreatePhpProject()
    {
        try
        {
            string siteDir = @"C:\XAMPP\htdocs\websitem";
            string indexPath = Path.Combine(siteDir, "index.php");
            string xamppControlPath = @"C:\XAMPP\xampp-control.exe";

            Directory.CreateDirectory(siteDir);
            File.WriteAllText(indexPath, "<?php echo \"Merhaba Dünya!\"; ?>\r\n", Encoding.UTF8);

            if (File.Exists(xamppControlPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = xamppControlPath,
                    UseShellExecute = true
                });
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "code",
                    Arguments = $"\"{indexPath}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                // PATH'te code yoksa sessiz geç
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{siteDir}\"",
                UseShellExecute = true
            });

            SetStatus("PHP projesi hazır");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"PHP projesi oluşturulurken hata oluştu:\n{ex.Message}",
                "TOOLS",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OpenUrl(string url, string statusLabel)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
            SetStatus(statusLabel);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Bağlantı açılamadı:\n{ex.Message}",
                "TOOLS",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void GeminiCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            OpenUrl("https://gemini.google.com", "Gemini açıldı");
    }

    private void TempMailCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            OpenUrl("https://temp-mail.org", "Temp Mail açıldı");
    }

    private void TranslateCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            OpenUrl("https://translate.google.com", "Google Çeviri açıldı");
    }

    private void ChatGptCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            OpenUrl("https://chatgpt.com", "ChatGPT açıldı");
    }
}

internal sealed class RegionSelectionWindow : Window
{
    private readonly Canvas canvas;
    private readonly Rectangle selectionBox;
    private Point startPoint;
    private bool isDragging;
    private Int32Rect? resultRect;

    private RegionSelectionWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0));
        Topmost = true;
        ShowInTaskbar = false;
        Cursor = System.Windows.Input.Cursors.Cross;

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        selectionBox = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(67, 136, 255)),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(45, 67, 136, 255)),
            Visibility = Visibility.Collapsed
        };

        canvas = new Canvas();
        canvas.Children.Add(selectionBox);
        Content = canvas;

        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        KeyDown += OnKeyDown;
    }

    public static Int32Rect? SelectRegion()
    {
        RegionSelectionWindow window = new RegionSelectionWindow();
        window.ShowDialog();
        return window.resultRect;
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            resultRect = null;
            Close();
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        isDragging = true;
        startPoint = e.GetPosition(canvas);
        selectionBox.Visibility = Visibility.Visible;
        Canvas.SetLeft(selectionBox, startPoint.X);
        Canvas.SetTop(selectionBox, startPoint.Y);
        selectionBox.Width = 0;
        selectionBox.Height = 0;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!isDragging)
        {
            return;
        }

        Point current = e.GetPosition(canvas);
        double x = Math.Min(startPoint.X, current.X);
        double y = Math.Min(startPoint.Y, current.Y);
        double w = Math.Abs(current.X - startPoint.X);
        double h = Math.Abs(current.Y - startPoint.Y);

        Canvas.SetLeft(selectionBox, x);
        Canvas.SetTop(selectionBox, y);
        selectionBox.Width = w;
        selectionBox.Height = h;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!isDragging)
        {
            return;
        }

        isDragging = false;
        ReleaseMouseCapture();

        Point endPoint = e.GetPosition(canvas);
        double x = Math.Min(startPoint.X, endPoint.X);
        double y = Math.Min(startPoint.Y, endPoint.Y);
        double w = Math.Abs(endPoint.X - startPoint.X);
        double h = Math.Abs(endPoint.Y - startPoint.Y);

        Matrix transformToDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        int pixelX = (int)Math.Round((Left + x) * transformToDevice.M11);
        int pixelY = (int)Math.Round((Top + y) * transformToDevice.M22);
        int pixelW = (int)Math.Round(w * transformToDevice.M11);
        int pixelH = (int)Math.Round(h * transformToDevice.M22);

        if (pixelW > 4 && pixelH > 4)
        {
            resultRect = new Int32Rect(pixelX, pixelY, pixelW, pixelH);
        }

        Close();
    }
}