//
// VideoUpscaler.cs - FOOK Upscaler
// C#/.NET Wrapper for Real-ESRGAN (xinntao/realesrgan-ncnn-vulkan)
// Based on VideoInterpolator by Editing News, Evilfy (GPL v3.0)
// Modified by Emmanuel for FOOK Upscaler - 2026
// Distributed under the terms of the GNU General Public License v3.0.
// See https://www.gnu.org/licenses/gpl-3.0.html for details.
//

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FookUpscaler
{
    /// <summary>
    /// Represents the result of an external process execution.
    /// </summary>
    public class ProcessExecutionResult
    {
        public int ExitCode { get; }
        public string StandardOutput { get; }
        public string StandardError { get; }
        public bool Success => ExitCode == 0;

        public ProcessExecutionResult(int exitCode, string standardOutput, string standardError)
        {
            ExitCode = exitCode;
            StandardOutput = standardOutput;
            StandardError = standardError;
        }

        public override string ToString()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Exit Code: {ExitCode}");
            if (!string.IsNullOrWhiteSpace(StandardOutput))
            {
                sb.AppendLine("Standard Output:");
                sb.AppendLine(StandardOutput);
            }
            if (!string.IsNullOrWhiteSpace(StandardError))
            {
                sb.AppendLine("Standard Error:");
                sb.AppendLine(StandardError);
            }
            return sb.ToString();
        }
    }

#if !NET5_0_OR_GREATER
    internal static class ProcessExtensions
    {
        public static Task WaitForExitAsync(this Process process, CancellationToken cancellationToken = default)
        {
            if (process.HasExited) return Task.CompletedTask;
            var tcs = new TaskCompletionSource<object?>();
            process.EnableRaisingEvents = true;
            process.Exited += (sender, args) => tcs.TrySetResult(null);
            if (cancellationToken != default)
            {
                cancellationToken.Register(() =>
                {
                    if (!process.HasExited)
                    {
                        try { process.CloseMainWindow(); } catch { }
                        if (!process.WaitForExit(100))
                            try { process.Kill(); } catch { }
                    }
                    tcs.TrySetCanceled(cancellationToken);
                });
            }
            return tcs.Task;
        }
    }
#endif

    /// <summary>
    /// The main class for upscaling videos using Real-ESRGAN and FFmpeg.
    /// </summary>
    public class VideoUpscaler
    {
        #region Public Properties

        // --- Executable Paths ---
        public string EsrganExecutablePath { get; }
        public string FfmpegExecutablePath { get; }
        public string FfprobeExecutablePath { get; }

        // --- ESRGAN Settings ---

        /// <summary>Model name to use. E.g. realesr-animevideov3, realesrgan-x4plus, realesrgan-x4plus-anime</summary>
        public string EsrganModelName { get; set; } = "realesr-animevideov3";

        /// <summary>GPU ID. Use "auto" for automatic selection, or "0","1" etc.</summary>
        public string EsrganGpuId { get; set; } = "auto";

        /// <summary>Upscale factor: 2, 3, or 4.</summary>
        public int EsrganScale { get; set; } = 4;

        /// <summary>Tile size for processing. 0 = auto. Use 128 if you get GPU out-of-memory errors.</summary>
        public string EsrganTileSize { get; set; } = "0";

        /// <summary>Enable TTA (Test-Time Augmentation) mode. Slower but slightly better quality.</summary>
        public bool EsrganTta { get; set; } = false;

        // --- FFmpeg and Processing Settings ---
        public string OutputVideoCodec { get; set; } = "libx264";
        public string OutputVideoCodecParams { get; set; } = "-crf 18";
        public string OutputPixelFormat { get; set; } = "yuv420p";
        public string IntermediateFrameFormat { get; set; } = "jpg";
        public int PngCompressionLevel { get; set; } = -1;
        public bool VerboseLogging { get; set; } = false;

        #endregion

        private string _tempSessionDirectory = "";

        /// <summary>
        /// Initializes a new instance of VideoUpscaler.
        /// </summary>
        /// <param name="esrganExecutablePath">Path to realesrgan-ncnn-vulkan.exe</param>
        /// <param name="ffmpegExecutablePath">Path to ffmpeg.exe</param>
        /// <param name="ffprobeExecutablePath">Optional path to ffprobe.exe</param>
        public VideoUpscaler(string esrganExecutablePath, string ffmpegExecutablePath, string? ffprobeExecutablePath = null)
        {
            if (string.IsNullOrWhiteSpace(esrganExecutablePath) || !File.Exists(esrganExecutablePath))
                throw new FileNotFoundException("Real-ESRGAN executable not found.", esrganExecutablePath);
            if (string.IsNullOrWhiteSpace(ffmpegExecutablePath) || !File.Exists(ffmpegExecutablePath))
                throw new FileNotFoundException("FFmpeg executable not found.", ffmpegExecutablePath);

            EsrganExecutablePath = Path.GetFullPath(esrganExecutablePath);
            FfmpegExecutablePath = Path.GetFullPath(ffmpegExecutablePath);

            if (!string.IsNullOrWhiteSpace(ffprobeExecutablePath) && File.Exists(ffprobeExecutablePath))
            {
                FfprobeExecutablePath = Path.GetFullPath(ffprobeExecutablePath);
            }
            else
            {
                string probePath = Path.Combine(Path.GetDirectoryName(FfmpegExecutablePath) ?? string.Empty, "ffprobe.exe");
                FfprobeExecutablePath = File.Exists(probePath) ? probePath : FfmpegExecutablePath;
                LogInternal(File.Exists(probePath)
                    ? $"FFprobe found next to FFmpeg: {FfprobeExecutablePath}"
                    : "WARNING: ffprobe.exe not found. Falling back to ffmpeg.exe.", isError: !File.Exists(probePath));
            }
            LogInternal("VideoUpscaler instance created successfully.");
        }

        /// <summary>
        /// Asynchronously upscales a video file using Real-ESRGAN.
        /// </summary>
        public async Task<ProcessExecutionResult> UpscaleVideoAsync(
            string inputVideoPath,
            string outputVideoPath,
            bool showConsoleWindows = false,
            bool useNvdecForDecoding = false,
            Action<string>? progressCallback = null,
            CancellationToken cancellationToken = default)
        {
            LogInternal($"Starting upscale for '{Path.GetFileName(inputVideoPath)}'");

            if (!File.Exists(inputVideoPath))
                return new ProcessExecutionResult(-1, "", $"Input file not found: {inputVideoPath}");
            if (Path.GetFullPath(inputVideoPath).Equals(Path.GetFullPath(outputVideoPath), StringComparison.OrdinalIgnoreCase))
                return new ProcessExecutionResult(-1, "", "Input and output file paths cannot be the same.");

            SetupTempDirectory();
            string inputFramesDir = Path.Combine(_tempSessionDirectory, "input_frames");
            string outputFramesDir = Path.Combine(_tempSessionDirectory, "output_frames");

            try
            {
                Directory.CreateDirectory(inputFramesDir);
                Directory.CreateDirectory(outputFramesDir);

                // 1. Get original FPS (stays the same — upscaling doesn't change framerate)
                var (originalFps, fpsResult) = await GetOriginalVideoFpsAsync(inputVideoPath, progressCallback, cancellationToken).ConfigureAwait(false);
                if (originalFps == null)
                    return new ProcessExecutionResult(fpsResult.ExitCode, fpsResult.StandardOutput, $"Failed to determine FPS. FFprobe error: {fpsResult.StandardError}");

                LogInternal($"Original FPS: {originalFps.Value:F3} — output will keep the same FPS.");

                // 2. Get audio stream start time
                var (audioStartTime, _) = await GetAudioStartTimeAsync(inputVideoPath, progressCallback, cancellationToken).ConfigureAwait(false);

                // 3. Extract frames
                progressCallback?.Invoke("[PHASE]Extracting frames...");
                string framePattern = $"frame_%08d.{IntermediateFrameFormat.ToLowerInvariant()}";
                var extractResult = await ExtractFramesAsync(inputVideoPath, inputFramesDir, framePattern, useNvdecForDecoding, showConsoleWindows, progressCallback, cancellationToken).ConfigureAwait(false);
                if (!extractResult.Success) return extractResult;
                // Signal extraction complete → snaps overall progress to 10%
                progressCallback?.Invoke("100.00%");

                // Count extracted frames
                int totalFrames = Directory.GetFiles(inputFramesDir, $"*.{IntermediateFrameFormat.ToLowerInvariant()}").Length;
                progressCallback?.Invoke($"[FRAMES]{totalFrames}");
                progressCallback?.Invoke($"[PHASE]Extracted {totalFrames} frames. Starting AI upscale...");

                // 4. Run Real-ESRGAN upscaling
                var esrganResult = await RunEsrganUpscaleAsync(inputFramesDir, outputFramesDir, showConsoleWindows, progressCallback, cancellationToken).ConfigureAwait(false);
                if (!esrganResult.Success) return esrganResult;
                // Signal upscale complete → snaps overall progress to 90%
                progressCallback?.Invoke("100.00%");

                // 5. Normalize output frame names (Real-ESRGAN adds _out suffix)
                int outputFrameCount = NormalizeOutputFrameNames(outputFramesDir, IntermediateFrameFormat, progressCallback);
                if (outputFrameCount == 0)
                    return new ProcessExecutionResult(-1, "", "Real-ESRGAN produced no output frames. Check GPU memory and tile size settings.");
                if (outputFrameCount != totalFrames)
                    progressCallback?.Invoke($"WARNING: Expected {totalFrames} frames but got {outputFrameCount}. Some frames may have failed to upscale.");

                // 6. Re-encode final video with original audio
                progressCallback?.Invoke("[PHASE]Encoding final video...");
                string esrganOutputPattern = $"frame_%08d.{IntermediateFrameFormat.ToLowerInvariant()}";
                var encodeResult = await EncodeFinalVideoAsync(outputVideoPath, outputFramesDir, esrganOutputPattern, originalFps.Value, inputVideoPath, audioStartTime, showConsoleWindows, progressCallback, cancellationToken).ConfigureAwait(false);
                if (!encodeResult.Success) return encodeResult;
                // Signal encoding complete → snaps overall progress to 100%
                progressCallback?.Invoke("100.00%");

                string successMessage = $"Upscale completed successfully. Output saved to: {outputVideoPath}";
                LogInternal(successMessage);
                return new ProcessExecutionResult(0, successMessage, "");
            }
            catch (OperationCanceledException)
            {
                LogInternal("Operation was canceled by the user.", isError: true);
                return new ProcessExecutionResult(-99, "", "Operation was canceled.");
            }
            catch (Exception ex)
            {
                LogInternal($"An unexpected error occurred: {ex.Message}", isError: true);
                return new ProcessExecutionResult(-1, "", $"Critical error: {ex.GetType().Name} - {ex.Message}\n{ex.StackTrace}");
            }
            finally
            {
                CleanupTempDirectory();
                LogInternal($"Upscale process finished for '{Path.GetFileName(inputVideoPath)}'.");
            }
        }

        #region Private Helper Methods

        private void LogInternal(string message, bool isError = false)
        {
            if (VerboseLogging)
                Console.WriteLine($"[FookUpscaler][{(isError ? "ERROR" : "INFO")}] {message}");
        }

        private string QuotePath(string path) => $"\"{path}\"";

        private async Task<ProcessExecutionResult> RunProcessAsync(
            string executablePath,
            string arguments,
            bool showWindow,
            string? workingDirectory = null,
            Action<string>? progressCallback = null,
            CancellationToken cancellationToken = default)
        {
            LogInternal($"Running: {Path.GetFileName(executablePath)} {arguments}");

            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = arguments,
                RedirectStandardOutput = !showWindow,
                RedirectStandardError = !showWindow,
                UseShellExecute = false,
                CreateNoWindow = !showWindow,
                WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory
            };

            using var process = new Process { StartInfo = psi };
            var stdOut = new StringBuilder();
            var stdErr = new StringBuilder();

            if (!showWindow)
            {
                process.OutputDataReceived += (_, args) =>
                {
                    if (args.Data != null) { progressCallback?.Invoke(args.Data); stdOut.AppendLine(args.Data); }
                };
                process.ErrorDataReceived += (_, args) =>
                {
                    if (args.Data != null) { progressCallback?.Invoke($"[stderr] {args.Data}"); stdErr.AppendLine(args.Data); }
                };
            }

            try { process.Start(); }
            catch (Exception ex)
            {
                LogInternal($"FAILED TO START PROCESS: {ex.Message}", isError: true);
                return new ProcessExecutionResult(-1, "", $"Failed to start process: {ex.Message}");
            }

            if (!showWindow)
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (!showWindow) await Task.Delay(150, CancellationToken.None).ConfigureAwait(false);

            LogInternal($"Process finished with exit code {process.ExitCode}", isError: process.ExitCode != 0);
            return new ProcessExecutionResult(process.ExitCode, stdOut.ToString(), stdErr.ToString());
        }

        private async Task<(double? Fps, ProcessExecutionResult Result)> GetOriginalVideoFpsAsync(string videoPath, Action<string>? cb, CancellationToken ct)
        {
            string args = $"-v error -select_streams v:0 -show_entries stream=r_frame_rate -of default=noprint_wrappers=1:nokey=1 {QuotePath(videoPath)}";
            var result = await RunProcessAsync(FfprobeExecutablePath, args, false, progressCallback: cb, cancellationToken: ct).ConfigureAwait(false);

            if (result.Success && !string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                string fpsString = result.StandardOutput.Trim();
                if (fpsString.Contains("/"))
                {
                    var parts = fpsString.Split('/');
                    if (double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double num) &&
                        double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double den) && den != 0)
                        return (num / den, result);
                }
                else if (double.TryParse(fpsString, NumberStyles.Any, CultureInfo.InvariantCulture, out double fpsVal))
                    return (fpsVal, result);
            }
            LogInternal("Failed to get or parse FPS.", isError: true);
            return (null, result);
        }

        private async Task<(double? StartTime, ProcessExecutionResult Result)> GetAudioStartTimeAsync(string videoPath, Action<string>? cb, CancellationToken ct)
        {
            string args = $"-v error -select_streams a:0 -show_entries stream=start_time -of default=noprint_wrappers=1:nokey=1 {QuotePath(videoPath)}";
            var result = await RunProcessAsync(FfprobeExecutablePath, args, false, progressCallback: cb, cancellationToken: ct).ConfigureAwait(false);

            if (result.Success && !string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                string s = result.StandardOutput.Trim();
                if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double startTime) && startTime > 0)
                    return (startTime, result);
            }
            return (null, result);
        }

        private async Task<ProcessExecutionResult> ExtractFramesAsync(string inputPath, string outputDir, string pattern, bool useNvdec, bool showCmd, Action<string>? cb, CancellationToken ct)
        {
            LogInternal("Extracting frames...");
            string hwaccel = useNvdec ? "-hwaccel nvdec " : "";
            var args = new StringBuilder();
            args.Append($"-y -nostdin {hwaccel}-i {QuotePath(inputPath)} ");
            if (IntermediateFrameFormat.Equals("png", StringComparison.OrdinalIgnoreCase) && PngCompressionLevel >= 0)
                args.Append($"-compression_level {PngCompressionLevel} ");
            args.Append(QuotePath(Path.Combine(outputDir, pattern)));

            var result = await RunProcessAsync(FfmpegExecutablePath, args.ToString(), showCmd, _tempSessionDirectory, cb, ct).ConfigureAwait(false);
            if (result.Success) LogInternal("Frames extracted successfully.");
            else LogInternal("Error during frame extraction.", isError: true);
            return result;
        }

        private async Task<ProcessExecutionResult> RunEsrganUpscaleAsync(string inputDir, string outputDir, bool showCmd, Action<string>? cb, CancellationToken ct)
        {
            LogInternal($"Starting Real-ESRGAN upscale (model: {EsrganModelName}, scale: {EsrganScale}x)...");
            var argsList = new List<string>
            {
                "-i", QuotePath(inputDir),
                "-o", QuotePath(outputDir),
                "-s", EsrganScale.ToString(),
                "-f", IntermediateFrameFormat.ToLowerInvariant()
            };

            if (!string.IsNullOrWhiteSpace(EsrganModelName))
                argsList.AddRange(new[] { "-n", EsrganModelName });
            if (!string.IsNullOrWhiteSpace(EsrganGpuId) && EsrganGpuId.ToLowerInvariant() != "auto")
                argsList.AddRange(new[] { "-g", EsrganGpuId });
            if (EsrganTileSize != "0")
                argsList.AddRange(new[] { "-t", EsrganTileSize });
            if (EsrganTta)
                argsList.Add("-x");
            if (VerboseLogging)
                argsList.Add("-v");

            var result = await RunProcessAsync(EsrganExecutablePath, string.Join(" ", argsList), showCmd, Path.GetDirectoryName(EsrganExecutablePath), cb, ct).ConfigureAwait(false);
            if (result.Success) LogInternal("Real-ESRGAN upscale finished.");
            else LogInternal("Error during Real-ESRGAN upscale.", isError: true);
            return result;
        }

        private async Task<ProcessExecutionResult> EncodeFinalVideoAsync(string outputPath, string framesDir, string pattern, double fps, string originalVideoPath, double? audioOffset, bool showCmd, Action<string>? cb, CancellationToken ct)
        {
            LogInternal("Encoding final video...");
            var outputDir = Path.GetDirectoryName(outputPath);
            if (outputDir != null && !Directory.Exists(outputDir)) Directory.CreateDirectory(outputDir);

            // Get total duration so we can calculate encoding progress
            var duration = await GetVideoDurationAsync(originalVideoPath, ct).ConfigureAwait(false);

            var args = new StringBuilder();
            args.Append("-y -nostdin ");
            if (audioOffset.HasValue && audioOffset.Value > 0)
                args.Append($"-itsoffset {audioOffset.Value.ToString(CultureInfo.InvariantCulture)} ");
            args.Append($"-framerate {fps.ToString(CultureInfo.InvariantCulture)} -start_number 1 -i {QuotePath(Path.Combine(framesDir, pattern))} ");
            args.Append($"-i {QuotePath(originalVideoPath)} ");
            args.Append("-map 0:v:0 -map 1:a? -map 1:s? ");
            args.Append($"-c:v {OutputVideoCodec} {OutputVideoCodecParams} -pix_fmt {OutputPixelFormat} ");
            args.Append("-c:a copy -c:s copy -shortest ");
            args.Append("-map_metadata 1 ");
            args.Append("-progress pipe:1 -loglevel warning ");
            args.Append(QuotePath(outputPath));

            // Wrap callback to parse FFmpeg progress output into percentages
            Action<string>? wrappedCb = cb;
            if (cb != null && duration.HasValue && duration.Value > 0)
            {
                double totalMicroseconds = duration.Value * 1_000_000.0;
                wrappedCb = (string msg) =>
                {
                    // FFmpeg -progress outputs "out_time_us=<microseconds>" lines
                    if (msg.StartsWith("out_time_us="))
                    {
                        if (long.TryParse(msg.Substring(12), out long us) && us >= 0)
                        {
                            double pct = Math.Min(us / totalMicroseconds * 100.0, 100.0);
                            cb($"{pct:F2}%");
                        }
                        return;
                    }
                    // Pass through other messages (warnings, errors)
                    if (!msg.StartsWith("out_time=") && !msg.StartsWith("frame=") &&
                        !msg.StartsWith("fps=") && !msg.StartsWith("stream_") &&
                        !msg.StartsWith("bitrate=") && !msg.StartsWith("total_size=") &&
                        !msg.StartsWith("speed=") && !msg.StartsWith("dup_frames=") &&
                        !msg.StartsWith("drop_frames=") && !msg.StartsWith("progress=") &&
                        !msg.StartsWith("out_time_ms="))
                    {
                        cb(msg);
                    }
                };
            }

            var result = await RunProcessAsync(FfmpegExecutablePath, args.ToString(), showCmd, _tempSessionDirectory, wrappedCb, ct).ConfigureAwait(false);
            if (result.Success) LogInternal("Final video encoded successfully.");
            else LogInternal("Error during final video encoding.", isError: true);
            return result;
        }

        private async Task<double?> GetVideoDurationAsync(string videoPath, CancellationToken ct)
        {
            string args = $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 {QuotePath(videoPath)}";
            var result = await RunProcessAsync(FfprobeExecutablePath, args, false, cancellationToken: ct).ConfigureAwait(false);
            if (result.Success && double.TryParse(result.StandardOutput.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out double dur))
                return dur;
            return null;
        }

        private void SetupTempDirectory()
        {
            string appBasePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FookUpscaler");
            _tempSessionDirectory = Path.Combine(appBasePath, "TempProcessingData", "Session_" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(_tempSessionDirectory);

        }


        private int NormalizeOutputFrameNames(string outputDir, string format, Action<string>? progressCallback)
        {
            // Real-ESRGAN adds "_out" suffix to output files by default.
            // e.g. frame_00000001.png -> frame_00000001_out.png
            // Rename them back so FFmpeg's %08d pattern can find them.
            string ext = format.ToLowerInvariant();
            string suffix = $"_out.{ext}";
            var files = Directory.GetFiles(outputDir, $"*_out.{ext}");

            if (files.Length > 0)
            {
                progressCallback?.Invoke($"Renaming {files.Length} output frames (removing _out suffix)...");
                foreach (var file in files)
                {
                    string newName = file.Replace(suffix, $".{ext}");
                    if (!File.Exists(newName))
                        File.Move(file, newName);
                }
            }

            return Directory.GetFiles(outputDir, $"*.{ext}").Length;
        }

        private void CleanupTempDirectory()
        {
            if (string.IsNullOrEmpty(_tempSessionDirectory) || !Directory.Exists(_tempSessionDirectory)) return;
            if (_tempSessionDirectory.Contains("TempProcessingData") && _tempSessionDirectory.Contains("Session_"))
            {
                try { Directory.Delete(_tempSessionDirectory, true); LogInternal("Temp directory cleaned up."); }
                catch (Exception ex) { LogInternal($"Failed to delete temp directory: {ex.Message}", isError: true); }
            }
        }

        #endregion
    }
}
