using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace FookUpscaler
{
    public partial class MainWindow : Window
    {
        private string _inputFile = "";
        private string _outputFile = "";
        private CancellationTokenSource? _cts;
        private readonly string _settingsPath;

        // Progress tracking
        private int _totalFrames = 0;
        private double _lastOverallPercent = 0;
        private string _currentPhase = "Initializing";

        // Preview generation counter (guards against stale async results on rapid file drops)
        private int _previewGeneration = 0;

        // UI throttle — prevent flooding the dispatcher with progress updates
        private DateTime _lastUiUpdate = DateTime.MinValue;
        private static readonly TimeSpan UiUpdateInterval = TimeSpan.FromMilliseconds(150);

        public MainWindow()
        {
            InitializeComponent();

            _settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FookUpscaler", "settings.json");

            LoadGpuInfo();
            AutoDetectPaths();
            LoadSettings();
        }

        #region GPU Detection

        private void LoadGpuInfo()
        {
            CmbGpu.Items.Clear();
            CmbGpu.Items.Add(new ComboBoxItem { Content = "Auto (Recommended)", Tag = "auto" });

            try
            {
                var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT Name, DriverVersion, AdapterRAM FROM Win32_VideoController");
                int index = 0;
                string primaryGpu = "";
                string driverVer = "";
                long vramBytes = 0;

                foreach (System.Management.ManagementObject obj in searcher.Get())
                {
                    string name = obj["Name"]?.ToString() ?? $"GPU {index}";
                    string driver = obj["DriverVersion"]?.ToString() ?? "Unknown";
                    long ram = 0;
                    if (obj["AdapterRAM"] != null)
                        long.TryParse(obj["AdapterRAM"].ToString(), out ram);

                    CmbGpu.Items.Add(new ComboBoxItem { Content = $"[{index}]  {name}", Tag = index.ToString() });

                    if (index == 0)
                    {
                        primaryGpu = name;
                        driverVer = driver;
                        vramBytes = ram;
                    }
                    index++;
                }

                if (!string.IsNullOrEmpty(primaryGpu))
                {
                    TxtGpuName.Text = primaryGpu;
                    TxtGpuName.ToolTip = primaryGpu;
                    TxtGpuDriver.Text = $"Driver {driverVer}";
                    TxtGpuStatus.Text = "Ready";
                    GpuStatusDot.Fill = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#4ADE80"));
                }
                else
                {
                    TxtGpuName.Text = "No GPU detected";
                    TxtGpuDriver.Text = "";
                    TxtGpuStatus.Text = "Unavailable";
                    GpuStatusDot.Fill = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#F87171"));
                }
            }
            catch
            {
                TxtGpuName.Text = "Detection failed";
                TxtGpuDriver.Text = "";
                TxtGpuStatus.Text = "Error";
                GpuStatusDot.Fill = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString("#F87171"));
            }

            CmbGpu.SelectedIndex = 0;
        }

        #endregion

        #region Auto Path Detection

        private void AutoDetectPaths()
        {
            string appDir = AppContext.BaseDirectory;

            string esrganPath = FindExecutable("realesrgan-ncnn-vulkan.exe", appDir);
            TxtEsrganPath.Text = esrganPath;

            string ffmpegPath = FindExecutable("ffmpeg.exe", appDir);
            TxtFfmpegPath.Text = ffmpegPath;

            UpdatePathStatus();
        }

        private string FindExecutable(string exeName, string appDir)
        {
            string[] searchDirs = new[]
            {
                Path.Combine(appDir, "bin"),
                appDir,
                Path.Combine(appDir, "tools"),
                Path.Combine(appDir, "lib"),
            };

            foreach (var dir in searchDirs)
            {
                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }

            var pathDirs = Environment.GetEnvironmentVariable("PATH")?.Split(';') ?? Array.Empty<string>();
            foreach (var dir in pathDirs)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }

            return Path.Combine("bin", exeName);
        }

        private void UpdatePathStatus()
        {
            bool esrganOk = File.Exists(TxtEsrganPath.Text);
            bool ffmpegOk = File.Exists(TxtFfmpegPath.Text);

            if (esrganOk && ffmpegOk)
            {
                PathStatusText.Text = "All executables detected automatically";
                PathStatusDot.Fill = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString("#4ADE80"));
            }
            else
            {
                var missing = new System.Collections.Generic.List<string>();
                if (!esrganOk) missing.Add("Real-ESRGAN");
                if (!ffmpegOk) missing.Add("FFmpeg");
                PathStatusText.Text = $"Missing: {string.Join(", ", missing)} - please set paths manually";
                PathStatusDot.Fill = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString("#D4A048"));
            }
        }

        #endregion

        #region Settings Persistence

        private void LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsPath))
                {
                    var json = File.ReadAllText(_settingsPath);
                    var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("EsrganPath", out var ep) && !string.IsNullOrWhiteSpace(ep.GetString()))
                        TxtEsrganPath.Text = ep.GetString()!;
                    if (root.TryGetProperty("FfmpegPath", out var fp) && !string.IsNullOrWhiteSpace(fp.GetString()))
                        TxtFfmpegPath.Text = fp.GetString()!;
                    if (root.TryGetProperty("OutputFolder", out var of) && !string.IsNullOrWhiteSpace(of.GetString()))
                        TxtOutputPath.Text = of.GetString()!;
                    if (root.TryGetProperty("Codec", out var codec))
                        SelectComboByTag(CmbCodec, codec.GetString() ?? "libx264");
                    if (root.TryGetProperty("Crf", out var crf))
                        SelectComboByTag(CmbQuality, crf.GetString() ?? "18");
                    if (root.TryGetProperty("TileSize", out var ts))
                        SelectComboByTag(CmbTileSize, ts.GetString() ?? "0");

                    doc.Dispose();
                }
            }
            catch { }

            UpdatePathStatus();
        }

        private static void SelectComboByTag(ComboBox cmb, string tag)
        {
            for (int i = 0; i < cmb.Items.Count; i++)
            {
                if (cmb.Items[i] is ComboBoxItem item && item.Tag?.ToString() == tag)
                {
                    cmb.SelectedIndex = i;
                    return;
                }
            }
        }

        private void SaveSettings()
        {
            try
            {
                var dir = Path.GetDirectoryName(_settingsPath)!;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var settings = new
                {
                    EsrganPath = TxtEsrganPath.Text,
                    FfmpegPath = TxtFfmpegPath.Text,
                    OutputFolder = TxtOutputPath.Text == "Same folder as input" ? "" : TxtOutputPath.Text,
                    Codec = (CmbCodec.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "libx264",
                    Crf = (CmbQuality.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "18",
                    TileSize = (CmbTileSize.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "0"
                };

                File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        #endregion

        #region Navigation

        private void SetPage(UIElement page, Button activeBtn)
        {
            PageMain.Visibility = Visibility.Collapsed;
            PageLogs.Visibility = Visibility.Collapsed;
            PageSettings.Visibility = Visibility.Collapsed;
            PageInfo.Visibility = Visibility.Collapsed;
            PageBatch.Visibility = Visibility.Collapsed;
            page.Visibility = Visibility.Visible;

            foreach (var btn in new[] { BtnMain, BtnBatch, BtnSettings, BtnLogs, BtnInfo })
                btn.Style = (Style)FindResource("SideBtn");
            activeBtn.Style = (Style)FindResource("SideBtnActive");
        }

        private void BtnMain_Click(object sender, RoutedEventArgs e) => SetPage(PageMain, BtnMain);
        private void BtnLogs_Click(object sender, RoutedEventArgs e) => SetPage(PageLogs, BtnLogs);
        private void BtnSettings_Click(object sender, RoutedEventArgs e) { UpdatePathStatus(); SetPage(PageSettings, BtnSettings); }
        private void BtnInfo_Click(object sender, RoutedEventArgs e) => SetPage(PageInfo, BtnInfo);
        private void BtnBatch_Click(object sender, RoutedEventArgs e) => SetPage(PageBatch, BtnBatch);

        #endregion

        #region File Handling

        private void DropZone_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void DropZone_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (files.Length > 0) SetInputFile(files[0]);
            }
        }

        private void DropZone_Click(object sender, MouseButtonEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "Video Files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.flv;*.webm|All Files|*.*"
            };
            if (dlg.ShowDialog() == true) SetInputFile(dlg.FileName);
        }

        private void SetInputFile(string path)
        {
            _inputFile = path;
            int generation = ++_previewGeneration;

            // Switch from drop zone to comparison/preview area
            DropZone.Visibility = Visibility.Collapsed;
            ComparisonGrid.Visibility = Visibility.Visible;
            ComparisonGrid.Cursor = Cursors.Arrow;

            // Reset comparison state for new file
            ImgOriginal.Source = null;
            ImgUpscaled.Source = null;
            DividerLine.Visibility = Visibility.Collapsed;
            LblUpscaledBorder.Visibility = Visibility.Collapsed;
            BadgeUpscaledRes.Visibility = Visibility.Collapsed;
            TxtOrigRes.Text = "";
            TxtUpscaledRes.Text = "";

            // Hide completion buttons
            BtnPlayOutput.Visibility = Visibility.Collapsed;
            BtnOpenFolder.Visibility = Visibility.Collapsed;

            // Show file info
            var fi = new FileInfo(path);
            TxtFileInfo.Text = $"{Path.GetFileName(path)}  |  {fi.Length / (1024.0 * 1024.0):F1} MB";
            FileInfoOverlay.Visibility = Visibility.Visible;

            // Extract a preview frame from the original video
            _ = ExtractOriginalPreviewAsync(generation);
        }

        private async Task ExtractOriginalPreviewAsync(int generation)
        {
            string ffmpeg = "";
            string inputFile = "";
            Dispatcher.Invoke(() =>
            {
                ffmpeg = TxtFfmpegPath.Text.Trim();
                inputFile = _inputFile;
            });
            if (!File.Exists(ffmpeg) || string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile))
                return;

            string previewDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FookUpscaler", "preview");
            Directory.CreateDirectory(previewDir);

            string origFrame = Path.Combine(previewDir, "original.png");

            await RunFfmpegExtractFrame(ffmpeg, inputFile, origFrame);

            Dispatcher.Invoke(() =>
            {
                if (generation != _previewGeneration) return; // stale result, discard
                try
                {
                    if (File.Exists(origFrame))
                    {
                        ImgOriginal.Source = LoadBitmapImage(origFrame);
                        var bmp = (BitmapImage)ImgOriginal.Source;
                        TxtOrigRes.Text = $"{bmp.PixelWidth}x{bmp.PixelHeight}";
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"Preview frame load error: {ex.Message}");
                }
            });
        }

        private void BtnBrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new System.Windows.Forms.FolderBrowserDialog();
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                TxtOutputPath.Text = dlg.SelectedPath;
                TxtOutputPath.Foreground = new SolidColorBrush(Colors.White);
            }
        }

        private void BtnBrowseEsrgan_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Executable|*.exe" };
            if (dlg.ShowDialog() == true) TxtEsrganPath.Text = dlg.FileName;
        }

        private void BtnBrowseFfmpeg_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Executable|*.exe" };
            if (dlg.ShowDialog() == true) TxtFfmpegPath.Text = dlg.FileName;
        }

        #endregion

        #region Settings

        private void BtnSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            SaveSettings();
            UpdatePathStatus();
            StatusText.Text = "Settings saved.";
        }

        #endregion

        #region Logging

        private static readonly Regex PercentRegex = new(@"(\d+(?:\.\d+)?)\s*%", RegexOptions.Compiled);

        private bool _vramErrorDetected = false;

        private void AppendLog(string msg)
        {
            // Critical messages always go through immediately
            bool isCritical =
                msg.StartsWith("[PHASE]") ||
                msg.StartsWith("[FRAMES]") ||
                msg.Contains("vkAllocateMemory failed", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("VK_ERROR_OUT_OF_DEVICE_MEMORY", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("out of memory", StringComparison.OrdinalIgnoreCase);

            // Throttle non-critical updates to prevent UI flooding
            if (!isCritical)
            {
                var now = DateTime.UtcNow;
                if (now - _lastUiUpdate < UiUpdateInterval)
                    return;
                _lastUiUpdate = now;
            }

            // Use BeginInvoke (non-blocking) instead of Invoke
            Dispatcher.BeginInvoke(() =>
            {
                LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}\n");
                LogBox.ScrollToEnd();

                // Detect VRAM allocation failure
                if (!_vramErrorDetected &&
                    (msg.Contains("vkAllocateMemory failed", StringComparison.OrdinalIgnoreCase) ||
                     msg.Contains("VK_ERROR_OUT_OF_DEVICE_MEMORY", StringComparison.OrdinalIgnoreCase) ||
                     msg.Contains("out of memory", StringComparison.OrdinalIgnoreCase)))
                {
                    _vramErrorDetected = true;
                    StatusText.Text = "GPU out of VRAM! Try reducing Tile Size to 128.";
                    StatusText.Foreground = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#F87171"));

                    SelectComboByTag(CmbTileSize, "128");

                    MessageBox.Show(
                        "Your GPU ran out of video memory (VRAM).\n\n" +
                        "The tile size has been automatically reduced to 128.\n" +
                        "Please try again with the smaller tile size.\n\n" +
                        "If it still fails, try closing other GPU-intensive applications.",
                        "GPU VRAM Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                // Handle phase markers
                if (msg.StartsWith("[PHASE]"))
                {
                    _currentPhase = msg.Substring(7);
                    StatusText.Text = _currentPhase;

                    if (_currentPhase.Contains("Encoding") && _lastOverallPercent < 95.0)
                    {
                        _lastOverallPercent = 95.0;
                        ProgressBar.Value = _lastOverallPercent;
                        ProgressPercent.Text = $"{_lastOverallPercent:F1}%";
                        ProgressPercent.Foreground = new SolidColorBrush(
                            (Color)ColorConverter.ConvertFromString("#D4A048"));
                    }
                    return;
                }

                // Handle total frame count
                if (msg.StartsWith("[FRAMES]"))
                {
                    if (int.TryParse(msg.Substring(8), out int frames))
                        _totalFrames = frames;
                    return;
                }

                // Parse percentage
                var match = PercentRegex.Match(msg);
                if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double pct))
                {
                    pct = Math.Clamp(pct, 0, 100);

                    double overall;
                    if (_currentPhase.Contains("Extracting"))
                        overall = pct * 0.05;
                    else if (_currentPhase.Contains("Encoding"))
                        overall = 95.0 + (pct * 0.05);
                    else
                        overall = 5.0 + (pct * 0.90);

                    overall = Math.Min(overall, 100.0);
                    if (overall > _lastOverallPercent)
                        _lastOverallPercent = overall;

                    ProgressBar.Value = _lastOverallPercent;
                    ProgressPercent.Text = $"{_lastOverallPercent:F1}%";

                    if (_lastOverallPercent > 0)
                        ProgressPercent.Foreground = new SolidColorBrush(
                            (Color)ColorConverter.ConvertFromString("#D4A048"));

                    if (_totalFrames > 0 && !_currentPhase.Contains("Encoding") && !_currentPhase.Contains("Extracting"))
                    {
                        int currentFrame = (int)Math.Ceiling(pct / 100.0 * _totalFrames);
                        StatusText.Text = $"Upscaling frame {currentFrame}/{_totalFrames}  —  {_lastOverallPercent:F1}%";
                    }
                    else
                    {
                        StatusText.Text = $"{_currentPhase} ({_lastOverallPercent:F1}%)";
                    }
                }
                else if (!msg.StartsWith("[stderr]") || msg.Contains("error", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(msg) && msg.Length > 3)
                        StatusText.Text = msg.Length > 80 ? msg.Substring(0, 80) + "..." : msg;
                }
            });
        }

        private void ResetProgress()
        {
            _totalFrames = 0;
            _lastOverallPercent = 0;
            _currentPhase = "Initializing";
            _vramErrorDetected = false;
            ProgressBar.Value = 0;
            ProgressPercent.Text = "0%";
            ProgressPercent.Foreground = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#55555F"));
            BtnPlayOutput.Visibility = Visibility.Collapsed;
            BtnOpenFolder.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region Upscaling

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_inputFile))
            {
                MessageBox.Show("Please select a video file first.", "No Input", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var esrgan = TxtEsrganPath.Text.Trim();
            var ffmpeg = TxtFfmpegPath.Text.Trim();

            if (!File.Exists(esrgan))
            {
                MessageBox.Show($"Real-ESRGAN executable not found:\n{esrgan}\n\nPlease configure the path in Settings.",
                    "Missing Executable", MessageBoxButton.OK, MessageBoxImage.Error);
                SetPage(PageSettings, BtnSettings);
                return;
            }
            if (!File.Exists(ffmpeg))
            {
                MessageBox.Show($"FFmpeg executable not found:\n{ffmpeg}\n\nPlease configure the path in Settings.",
                    "Missing Executable", MessageBoxButton.OK, MessageBoxImage.Error);
                SetPage(PageSettings, BtnSettings);
                return;
            }

            BtnStart.IsEnabled = false;
            BtnCancel.IsEnabled = true;
            ResetProgress();
            StatusText.Text = "Starting...";
            StatusText.Foreground = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#8A8A96"));

            // Update GPU status
            GpuStatusDot.Fill = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#D4A048"));
            TxtGpuStatus.Text = "Processing";
            TxtGpuStatus.Foreground = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#D4A048"));

            var scaleText = (CmbScale.SelectedItem as ComboBoxItem)?.Content?.ToString()?.Replace("X", "") ?? "4";
            var model = (CmbModel.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "realesrgan-x4plus";
            var gpuTag = (CmbGpu.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
            var tileSize = (CmbTileSize.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "0";
            var codec = (CmbCodec.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "libx264";
            var crf = (CmbQuality.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "18";
            var outFolder = TxtOutputPath.Text == "Same folder as input"
                ? Path.GetDirectoryName(_inputFile) ?? ""
                : TxtOutputPath.Text;

            _outputFile = Path.Combine(outFolder,
                Path.GetFileNameWithoutExtension(_inputFile) + $"_fook{scaleText}x" + Path.GetExtension(_inputFile));

            _cts = new CancellationTokenSource();

            try
            {
                var upscaler = new VideoUpscaler(esrgan, ffmpeg)
                {
                    EsrganModelName = model,
                    EsrganScale = int.TryParse(scaleText, out int s) ? s : 4,
                    EsrganGpuId = gpuTag,
                    EsrganTileSize = string.IsNullOrEmpty(tileSize) ? "0" : tileSize,
                    OutputVideoCodec = codec,
                    OutputVideoCodecParams = $"-crf {crf}"
                };

                AppendLog($"Upscaling: {Path.GetFileName(_inputFile)} ({model}, {scaleText}x)");

                var result = await upscaler.UpscaleVideoAsync(
                    _inputFile, _outputFile,
                    showConsoleWindows: false,
                    useNvdecForDecoding: false,
                    progressCallback: msg => AppendLog(msg),
                    cancellationToken: _cts.Token);

                if (result.Success)
                {
                    ProgressBar.Value = 100;
                    ProgressPercent.Text = "100%";
                    StatusText.Text = "Upscale complete!";
                    StatusText.Foreground = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#4ADE80"));
                    AppendLog("Done! Saved to: " + _outputFile);

                    // Show completion action buttons
                    BtnPlayOutput.Visibility = Visibility.Visible;
                    BtnOpenFolder.Visibility = Visibility.Visible;

                    // Extract upscaled preview frame and enable comparison
                    _ = ExtractUpscaledPreviewAsync();

                    SystemSounds.Exclamation.Play();
                }
                else
                {
                    AppendLog("Error: " + result.StandardError);
                    StatusText.Text = "Upscale failed. Check logs for details.";
                    StatusText.Foreground = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#F87171"));
                }
            }
            catch (OperationCanceledException)
            {
                AppendLog("Cancelled.");
                StatusText.Text = "Cancelled.";
            }
            catch (Exception ex)
            {
                AppendLog("Exception: " + ex.Message);
                MessageBox.Show(ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            // Reset GPU status
            GpuStatusDot.Fill = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#4ADE80"));
            TxtGpuStatus.Text = "Ready";
            TxtGpuStatus.Foreground = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#4ADE80"));

            BtnStart.IsEnabled = true;
            BtnCancel.IsEnabled = false;
            _cts?.Dispose();
            _cts = null;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
            StatusText.Text = "Cancelling...";
        }

        #endregion

        #region Post-Completion Actions

        private void BtnPlayOutput_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_outputFile) && File.Exists(_outputFile))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(_outputFile) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not open video:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            else
            {
                MessageBox.Show("Output file not found. It may have been moved or deleted.", "Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_outputFile) && File.Exists(_outputFile))
            {
                Process.Start("explorer.exe", $"/select,\"{_outputFile}\"");
            }
            else
            {
                string folder = Path.GetDirectoryName(_outputFile) ?? "";
                if (Directory.Exists(folder))
                    Process.Start("explorer.exe", folder);
            }
        }

        #endregion

        #region Preview Comparison

        private async Task ExtractUpscaledPreviewAsync()
        {
            string ffmpeg = "";
            string outputFile = "";
            Dispatcher.Invoke(() =>
            {
                ffmpeg = TxtFfmpegPath.Text.Trim();
                outputFile = _outputFile;
            });
            if (!File.Exists(ffmpeg) || string.IsNullOrEmpty(outputFile) || !File.Exists(outputFile))
                return;

            string previewDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FookUpscaler", "preview");
            Directory.CreateDirectory(previewDir);

            string upscFrame = Path.Combine(previewDir, "upscaled.png");

            await RunFfmpegExtractFrame(ffmpeg, outputFile, upscFrame);

            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (File.Exists(upscFrame))
                    {
                        ImgUpscaled.Source = LoadBitmapImage(upscFrame);
                        var bmp = (BitmapImage)ImgUpscaled.Source;
                        TxtUpscaledRes.Text = $"{bmp.PixelWidth}x{bmp.PixelHeight}";

                        // Show the upscaled labels and divider
                        DividerLine.Visibility = Visibility.Visible;
                        LblUpscaledBorder.Visibility = Visibility.Visible;
                        BadgeUpscaledRes.Visibility = Visibility.Visible;
                        FileInfoOverlay.Visibility = Visibility.Collapsed;
                        ComparisonGrid.Cursor = Cursors.SizeWE;

                        // Initialize clip to show right half as upscaled
                        double w = ComparisonGrid.ActualWidth;
                        double h = ComparisonGrid.ActualHeight;
                        if (w > 0 && h > 0)
                        {
                            UpscaledClip.Rect = new Rect(w / 2, 0, w / 2, h);
                            DividerLine.X1 = w / 2;
                            DividerLine.X2 = w / 2;
                            DividerLine.Y2 = h;
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"Preview frame load error: {ex.Message}");
                }
            });
        }

        private static async Task RunFfmpegExtractFrame(string ffmpegPath, string videoPath, string outputPath)
        {
            // Try at 1s first, fall back to 0s (first frame) for very short videos
            foreach (var seekTime in new[] { "1", "0" })
            {
                try
                {
                    if (File.Exists(outputPath)) File.Delete(outputPath);
                    var psi = new ProcessStartInfo
                    {
                        FileName = ffmpegPath,
                        Arguments = $"-y -ss {seekTime} -i \"{videoPath}\" -frames:v 1 -q:v 2 \"{outputPath}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false
                    };
                    using var proc = Process.Start(psi);
                    if (proc != null)
                        await proc.WaitForExitAsync();
                    if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                        return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Frame extraction failed (ss={seekTime}): {ex.Message}");
                }
            }
        }

        private static BitmapImage LoadBitmapImage(string path)
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
                throw new InvalidOperationException("Image file is empty.");
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }

        private void Comparison_MouseMove(object sender, MouseEventArgs e)
        {
            if (ImgOriginal.Source == null || ImgUpscaled.Source == null) return;

            var pos = e.GetPosition(ComparisonGrid);
            double x = Math.Clamp(pos.X, 0, ComparisonGrid.ActualWidth);
            UpdateComparisonDivider(x);
        }

        private void ComparisonGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (ImgOriginal.Source != null && ImgUpscaled.Source != null)
                UpdateComparisonDivider(ComparisonGrid.ActualWidth / 2);
        }

        private void UpdateComparisonDivider(double x)
        {
            double h = ComparisonGrid.ActualHeight;
            double w = ComparisonGrid.ActualWidth;
            if (w <= 0 || h <= 0) return;

            UpscaledClip.Rect = new Rect(x, 0, w - x, h);

            DividerLine.X1 = x;
            DividerLine.X2 = x;
            DividerLine.Y2 = h;
        }

        #endregion

        #region Other

        private void BtnClearLogs_Click(object sender, RoutedEventArgs e) => LogBox.Clear();

        private void BtnBatchAdd_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "Video Files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.flv;*.webm|All Files|*.*",
                Multiselect = true
            };
            if (dlg.ShowDialog() == true)
                foreach (var f in dlg.FileNames)
                    BatchList.Items.Add(f);
        }

        private void BtnBatchRemove_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in BatchList.SelectedItems.Cast<object>().ToList())
                BatchList.Items.Remove(item);
        }

        private void BtnBatchClear_Click(object sender, RoutedEventArgs e) => BatchList.Items.Clear();

        #endregion
    }
}
