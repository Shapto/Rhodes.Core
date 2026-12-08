using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Rhodes.Core.Media;

/// <summary>
/// What ffprobe says about a video: length, picture size and codec, and whether it has sound.
/// </summary>
public sealed record VideoInfo(double DurationSeconds, int Width, int Height, string VideoCodec, bool HasAudio)
{
    public string Describe() => $"{FormatTime(DurationSeconds)} long, {Width}×{Height}, {VideoCodec}, {(HasAudio ? "with sound" : "no sound")}";

    public static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// One still from a video: when it is and the JPEG.
/// </summary>
public sealed record VideoFrame(double Seconds, byte[] JpegBytes);

/// <summary>
/// Thrown when a video can't be read; the message says why, in words for Closure or Shapto (ffmpeg missing, a codec it lacks).
/// </summary>
public sealed class VideoReadException(string message) : Exception(message);

/// <summary>
/// Reads videos with ffmpeg on the laptop: their details, stills at chosen times (for a vision model, which can't take
/// video itself), and, when Media:TranscribeCommand is set, what's said in them. Nothing here changes the video.
/// </summary>
public static class VideoReader
{
    public const int FrameWidth = 768;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TranscribeTimeout = TimeSpan.FromMinutes(15);

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v", ".flv", ".wmv", ".mpg", ".mpeg", ".ts" };

    /// <summary>
    /// A command that prints a transcript of a 16 kHz mono WAV file, with {wav} where the file goes; for example
    /// "whisper-cli -m /home/sinclair/models/ggml-base.en.bin -nt -f {wav}". Empty means no transcripts. Set at startup.
    /// </summary>
    public static string? TranscribeCommand { get; set; }

    public static bool IsVideo(string fileName) => VideoExtensions.Contains(Path.GetExtension(fileName));

    public static async Task<VideoInfo> ProbeAsync(string videoPath, CancellationToken cancellationToken)
    {
        var (exitCode, output, errors) = await RunAsync("ffprobe", ["-v", "error", "-show_entries", "format=duration:stream=codec_type,codec_name,width,height", "-of", "json", videoPath], ProbeTimeout, cancellationToken);
        if (exitCode != 0)
        {
            throw new VideoReadException($"ffprobe couldn't read it: {LastLine(errors)}");
        }

        var probe = JsonNode.Parse(output);
        var streams = probe?["streams"] as JsonArray ?? [];
        var videoStream = streams.FirstOrDefault(stream => stream?["codec_type"]?.GetValue<string>() == "video") ?? throw new VideoReadException("it has no video stream.");
        var durationText = probe?["format"]?["duration"]?.GetValue<string>();
        var duration = double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDuration) ? parsedDuration : 0;
        return new VideoInfo(
            duration,
            videoStream["width"]?.GetValue<int>() ?? 0,
            videoStream["height"]?.GetValue<int>() ?? 0,
            videoStream["codec_name"]?.GetValue<string>() ?? "unknown codec",
            streams.Any(stream => stream?["codec_type"]?.GetValue<string>() == "audio"));
    }

    /// <summary>
    /// Evenly spread times inside [startSeconds, endSeconds], away from the very ends (first and last frames are often black).
    /// </summary>
    public static IReadOnlyList<double> SpreadTimes(double startSeconds, double endSeconds, int count)
    {
        var length = Math.Max(0, endSeconds - startSeconds);
        return Enumerable.Range(0, count)
            .Select(frameIndex => startSeconds + length * (frameIndex + 0.5) / count)
            .ToList();
    }

    /// <summary>
    /// JPEG stills at the given times, FrameWidth pixels wide.
    /// </summary>
    public static async Task<IReadOnlyList<VideoFrame>> ExtractFramesAsync(string videoPath, IEnumerable<double> times, CancellationToken cancellationToken)
    {
        var frames = new List<VideoFrame>();
        var temporaryFolder = Directory.CreateTempSubdirectory("rhodes-frames-").FullName;
        try
        {
            foreach (var (time, frameIndex) in times.Select((time, frameIndex) => (time, frameIndex)))
            {
                var framePath = Path.Combine(temporaryFolder, $"{frameIndex:D3}.jpg");
                var seekText = time.ToString("0.###", CultureInfo.InvariantCulture);
                var (exitCode, _, errors) = await RunAsync("ffmpeg", ["-v", "error", "-ss", seekText, "-i", videoPath, "-frames:v", "1", "-vf", $"scale={FrameWidth}:-2", "-q:v", "4", "-y", framePath], FrameTimeout, cancellationToken);
                if (exitCode != 0 || !File.Exists(framePath))
                {
                    throw new VideoReadException($"ffmpeg couldn't take a still at {VideoInfo.FormatTime(time)}: {LastLine(errors)}");
                }

                frames.Add(new VideoFrame(time, await File.ReadAllBytesAsync(framePath, cancellationToken)));
            }

            return frames;
        }
        finally
        {
            Directory.Delete(temporaryFolder, recursive: true);
        }
    }

    /// <summary>
    /// What's said in the video, or null when there's no transcribe command or no sound. Throws when the command fails.
    /// </summary>
    public static async Task<string?> TranscribeAsync(string videoPath, VideoInfo videoInfo, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(TranscribeCommand) || !videoInfo.HasAudio)
        {
            return null;
        }

        var temporaryFolder = Directory.CreateTempSubdirectory("rhodes-audio-").FullName;
        try
        {
            var wavPath = Path.Combine(temporaryFolder, "audio.wav");
            var (convertExitCode, _, convertErrors) = await RunAsync("ffmpeg", ["-v", "error", "-i", videoPath, "-vn", "-ac", "1", "-ar", "16000", "-y", wavPath], TranscribeTimeout, cancellationToken);
            if (convertExitCode != 0)
            {
                throw new VideoReadException($"ffmpeg couldn't take the sound out: {LastLine(convertErrors)}");
            }

            var commandLine = TranscribeCommand.Replace("{wav}", "'" + wavPath + "'", StringComparison.Ordinal);
            var (exitCode, output, errors) = await RunAsync("bash", ["-c", commandLine], TranscribeTimeout, cancellationToken);
            if (exitCode != 0)
            {
                throw new VideoReadException($"the transcribe command failed: {LastLine(errors.Length > 0 ? errors : output)}");
            }

            return output.Trim();
        }
        finally
        {
            Directory.Delete(temporaryFolder, recursive: true);
        }
    }

    /// <summary>
    /// An image file (png, jpg, webp, bmp, gif, tiff…) as a JPEG a vision model can take, its longest side at most
    /// maximumSide pixels. crop, when given, is a region in fractions of the image (0–1): only that part is kept, and a small
    /// part is scaled up to maximumSide so fine text stays readable. Returns the JPEG and the original size.
    /// </summary>
    public static async Task<(byte[] JpegBytes, int OriginalWidth, int OriginalHeight)> ExtractImageAsync(string imagePath, (double X, double Y, double Width, double Height)? crop, int maximumSide, CancellationToken cancellationToken)
    {
        var (probeExitCode, probeOutput, probeErrors) = await RunAsync("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0:s=x", imagePath], ProbeTimeout, cancellationToken);
        var sizeParts = probeOutput.Trim().Split('\n')[0].Split('x');
        if (probeExitCode != 0 || sizeParts.Length != 2 || !int.TryParse(sizeParts[0], out var originalWidth) || !int.TryParse(sizeParts[1], out var originalHeight))
        {
            throw new VideoReadException($"ffprobe couldn't read it as an image: {LastLine(probeErrors)}");
        }

        var side = maximumSide.ToString(CultureInfo.InvariantCulture);
        // Whole images only ever shrink; a crop is scaled to fit maximumSide either way, so a small region gets bigger.
        var filters = crop is { } cropRegion
            ? string.Create(CultureInfo.InvariantCulture, $"crop=iw*{cropRegion.Width:0.####}:ih*{cropRegion.Height:0.####}:iw*{cropRegion.X:0.####}:ih*{cropRegion.Y:0.####},scale=w={side}:h={side}:force_original_aspect_ratio=decrease:force_divisible_by=2")
            : $"scale=w='min({side},iw)':h='min({side},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";
        var temporaryFolder = Directory.CreateTempSubdirectory("rhodes-image-").FullName;
        try
        {
            var outputPath = Path.Combine(temporaryFolder, "image.jpg");
            var (exitCode, _, errors) = await RunAsync("ffmpeg", ["-v", "error", "-i", imagePath, "-frames:v", "1", "-vf", filters + ",format=yuvj420p", "-q:v", "3", "-y", outputPath], FrameTimeout, cancellationToken);
            if (exitCode != 0 || !File.Exists(outputPath))
            {
                throw new VideoReadException($"ffmpeg couldn't convert it: {LastLine(errors)}");
            }

            return (await File.ReadAllBytesAsync(outputPath, cancellationToken), originalWidth, originalHeight);
        }
        finally
        {
            Directory.Delete(temporaryFolder, recursive: true);
        }
    }

    private static async Task<(int? ExitCode, string Output, string Errors)> RunAsync(string program, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new VideoReadException($"{program} didn't start.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new VideoReadException($"{program} isn't installed on the laptop. Install ffmpeg (Fedora: the ffmpeg-free package, or ffmpeg from RPM Fusion for every codec).");
        }

        using (process)
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorsTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                throw new VideoReadException($"{program} took over {timeout.TotalMinutes:0.#} min and was stopped.");
            }

            return (process.ExitCode, await outputTask, await errorsTask);
        }
    }

    private static string LastLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "no details" : lines[^1];
    }

    /// <summary>
    /// The text that goes with a video's stills: its details, what time each still is from, and the transcript if there is one.
    /// </summary>
    public static string DescribeForModel(string name, VideoInfo videoInfo, IReadOnlyList<double> frameTimes, string? transcript, bool framesShown)
    {
        var builder = new StringBuilder();
        builder.Append($"Video {name}: {videoInfo.Describe()}.");
        if (frameTimes.Count > 0)
        {
            builder.Append(framesShown ? $" {frameTimes.Count} stills from it come with this, in order, at " : $" Stills were taken at ");
            builder.Append(string.Join(", ", frameTimes.Select(VideoInfo.FormatTime))).Append('.');
            builder.Append(framesShown ? " That's all you can see of it: say what's between them only if the stills or the transcript show it." : " The model you run on can't see images, so you can't see them.");
        }

        builder.Append(transcript is null ? (videoInfo.HasAudio ? " There's no transcript of its sound (no transcribe command is set up)." : "") : $"\nTranscript of its sound:\n{transcript}");
        return builder.ToString();
    }
}
