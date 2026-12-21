using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rhodes.Core.Documents;
using Rhodes.Core.Web;

namespace Rhodes.Core.Chat;

/// <summary>
/// One stored attachment. Kind is "text" for anything read as text, "image" for a picture (MediaType says which format),
/// "video" for a video: FrameIds are image uploads of stills from it, taken at FrameTimes (seconds), and its text
/// (details and transcript) is what EstimatedTokens counts. "unreadable" is a file of a type nothing here can read:
/// it's kept as it is, and its text is the note of what the file is (TextExtractor.DescribeUnreadableFile).
/// </summary>
public sealed record UploadRecord(string Id, string FileName, int Characters, int EstimatedTokens, DateTimeOffset UploadedAt, string Kind = UploadStore.TextKind, string? MediaType = null, IReadOnlyList<string>? FrameIds = null, IReadOnlyList<double>? FrameTimes = null);

/// <summary>
/// Thrown when an upload can't be used; the message is shown to Shapto as is.
/// </summary>
public sealed class UploadRejectedException(string message) : Exception(message);

/// <summary>
/// Keeps files Shapto attaches in Data/uploads/{upload id}/: the original file plus a small upload.json.
/// Anything TextExtractor can read is accepted (any text file, .html, .pdf, Office and OpenDocument files, .epub, .jar,
/// and .zip/.7z/.rar/.tar/.tar.gz/.gz archives of those), the same as the knowledge library;
/// images (PNG, JPEG, GIF, BMP) are stored as images: whether she sees them depends on the model (LmStudio:Vision);
/// videos are read with ffmpeg into stills (which a vision model sees) plus their details and, if set up, a transcript;
/// a file of a type none of that reads is kept too, with a note of what the file is in place of its contents.
/// </summary>
public sealed partial class UploadStore
{
    public const double TokensPerCharacter = 0.3;
    public const string TextKind = "text";
    public const string ImageKind = "image";
    public const string VideoKind = "video";

    /// <summary>
    /// A file of a type nothing here can read: kept as it is, with TextExtractor's note of what the file is as its text.
    /// </summary>
    public const string UnreadableKind = "unreadable";

    /// <summary>
    /// How many stills an attached video gets. They're what a vision model sees of it, at about ImageTokenEstimate each.
    /// </summary>
    public const int VideoFrameCount = 8;

    private const long MaximumVideoBytes = 1024L * 1024 * 1024;
    private const string VideoTextFileName = "video.txt";

    /// <summary>
    /// A rough guess at what one image costs a vision model, for the context estimates; the real number depends on its size.
    /// </summary>
    public const int ImageTokenEstimate = 1000;

    private const int MaximumBytes = 25 * 1024 * 1024;
    private const int MaximumImageBytes = 10 * 1024 * 1024;
    private const string MetadataFileName = "upload.json";

    /// <summary>
    /// The image formats llama-server's image loader reads, with their media types.
    /// </summary>
    private static readonly Dictionary<string, string> ImageMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
    };

    /// <summary>
    /// Image formats that exist but can't be seen: the model's image loader can't read them, and their bytes can pass
    /// for text, so they never get extracted — they only get the note of what they are.
    /// </summary>
    private static readonly HashSet<string> UnsupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".webp", ".heic", ".heif", ".avif", ".tif", ".tiff" };
    private static readonly JsonSerializerOptions MetadataJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string uploadsFolder;

    public UploadStore(string uploadsFolder)
    {
        this.uploadsFolder = uploadsFolder;
        Directory.CreateDirectory(uploadsFolder);
    }

    public async Task<UploadRecord> SaveAsync(string originalFileName, Stream content, CancellationToken cancellationToken)
    {
        var fileName = MakeSafeFileName(originalFileName);
        var extension = Path.GetExtension(fileName);
        if (Media.VideoReader.IsVideo(fileName))
        {
            return await SaveVideoAsync(fileName, content, cancellationToken);
        }

        if (content.CanSeek && content.Length > MaximumBytes)
        {
            throw new UploadRejectedException($"{fileName} is over {MaximumBytes / 1024 / 1024} MB.");
        }

        using var memoryStream = new MemoryStream();
        await content.CopyToAsync(memoryStream, cancellationToken);
        if (memoryStream.Length > MaximumBytes)
        {
            throw new UploadRejectedException($"{fileName} is over {MaximumBytes / 1024 / 1024} MB.");
        }

        var fileBytes = memoryStream.ToArray();
        if (ImageMediaTypes.TryGetValue(extension, out var mediaType))
        {
            if (fileBytes.Length > MaximumImageBytes)
            {
                throw new UploadRejectedException($"{fileName} is over {MaximumImageBytes / 1024 / 1024} MB; images have to be smaller.");
            }

            var imageRecord = new UploadRecord(Guid.NewGuid().ToString("N")[..12], fileName, 0, ImageTokenEstimate, DateTimeOffset.Now, ImageKind, mediaType);
            await StoreAsync(imageRecord, fileBytes, cancellationToken);
            return imageRecord;
        }

        // A file of a type nothing reads — a WEBP image the model can't load, a DLL — is kept anyway: the note of what
        // the file is goes in place of its contents, so the file isn't lost and Closure knows what she was given.
        var text = UnsupportedImageExtensions.Contains(extension) ? null : TextExtractor.ExtractText(fileName, fileBytes);
        var record = text is null
            ? NewUnreadableRecord(fileName, fileBytes)
            : new UploadRecord(Guid.NewGuid().ToString("N")[..12], fileName, text.Length, (int)Math.Ceiling(text.Length * TokensPerCharacter), DateTimeOffset.Now);
        await StoreAsync(record, fileBytes, cancellationToken);
        return record;
    }

    /// <summary>
    /// The record for a file nothing can read: kept as it is, with the note of what the file is as its text.
    /// </summary>
    private static UploadRecord NewUnreadableRecord(string fileName, byte[] fileBytes)
    {
        var notice = TextExtractor.DescribeUnreadableFile(fileName, fileBytes);
        return new UploadRecord(Guid.NewGuid().ToString("N")[..12], fileName, notice.Length, (int)Math.Ceiling(notice.Length * TokensPerCharacter), DateTimeOffset.Now, UnreadableKind);
    }

    /// <summary>
    /// Returns the upload and its text (empty for an image, the note of what the file is for one that can't be read),
    /// or null if the id is malformed or nothing is stored under it.
    /// </summary>
    public (UploadRecord Record, string Text)? Load(string uploadId)
    {
        if (ReadRecord(uploadId) is { Kind: VideoKind } videoRecord)
        {
            var videoTextPath = Path.Combine(uploadsFolder, uploadId, VideoTextFileName);
            return (videoRecord, File.Exists(videoTextPath) ? File.ReadAllText(videoTextPath) : "");
        }

        if (LoadFile(uploadId) is not { } upload)
        {
            return null;
        }

        var text = IsImage(upload.Record) ? "" : LoadText(upload.Record, upload.FileBytes);
        return (upload.Record, text);
    }

    /// <summary>
    /// An upload's text when it's read back: the note of what the file is for one that can't be read, its
    /// re-extracted text otherwise (empty when even that fails).
    /// </summary>
    private static string LoadText(UploadRecord record, byte[] fileBytes)
    {
        if (record.Kind == UnreadableKind)
        {
            return TextExtractor.DescribeUnreadableFile(record.FileName, fileBytes);
        }

        return TextExtractor.ExtractText(record.FileName, fileBytes) ?? "";
    }

    /// <summary>
    /// The upload's record and the original file's bytes, or null if the id is malformed or nothing is stored under it.
    /// </summary>
    public (UploadRecord Record, byte[] FileBytes)? LoadFile(string uploadId)
    {
        if (string.IsNullOrEmpty(uploadId) || !UploadIdPattern().IsMatch(uploadId))
        {
            return null;
        }

        var metadataPath = Path.Combine(uploadsFolder, uploadId, MetadataFileName);
        if (!File.Exists(metadataPath))
        {
            return null;
        }

        var record = JsonSerializer.Deserialize<UploadRecord>(File.ReadAllText(metadataPath), MetadataJsonOptions);
        var filePath = Path.Combine(uploadsFolder, uploadId, record?.FileName ?? "");
        if (record is null || !File.Exists(filePath))
        {
            return null;
        }

        return (record, File.ReadAllBytes(filePath));
    }

    /// <summary>
    /// An image upload as a data URL ("data:image/png;base64,…"), the form a vision model takes it in; null if it isn't an image.
    /// </summary>
    public string? LoadImageDataUrl(string uploadId)
    {
        if (LoadFile(uploadId) is not { } upload || !IsImage(upload.Record))
        {
            return null;
        }

        return $"data:{upload.Record.MediaType};base64,{Convert.ToBase64String(upload.FileBytes)}";
    }

    /// <summary>
    /// Where an upload's original file is on disk, or null. For videos, which are too big to read into memory.
    /// </summary>
    public string? FindFilePath(string uploadId)
    {
        var record = ReadRecord(uploadId);
        var filePath = record is null ? null : Path.Combine(uploadsFolder, uploadId, record.FileName);
        return filePath is not null && File.Exists(filePath) ? filePath : null;
    }

    /// <summary>
    /// Stores a JPEG (a still from a video) as an image upload of its own, so it can be sent like any attached image.
    /// </summary>
    public async Task<UploadRecord> SaveImageAsync(string fileName, byte[] jpegBytes, CancellationToken cancellationToken)
    {
        var imageRecord = new UploadRecord(Guid.NewGuid().ToString("N")[..12], MakeSafeFileName(fileName), 0, ImageTokenEstimate, DateTimeOffset.Now, ImageKind, "image/jpeg");
        await StoreAsync(imageRecord, jpegBytes, cancellationToken);
        return imageRecord;
    }

    /// <summary>
    /// A video goes to disk as it arrives (it can be big), then gets its details, VideoFrameCount stills and, if a transcribe
    /// command is set, a transcript. A video ffmpeg can't read is refused and removed.
    /// </summary>
    private async Task<UploadRecord> SaveVideoAsync(string fileName, Stream content, CancellationToken cancellationToken)
    {
        var uploadId = Guid.NewGuid().ToString("N")[..12];
        var uploadFolder = Path.Combine(uploadsFolder, uploadId);
        Directory.CreateDirectory(uploadFolder);
        var videoPath = Path.Combine(uploadFolder, fileName);
        try
        {
            await using (var fileStream = File.Create(videoPath))
            {
                await content.CopyToAsync(fileStream, cancellationToken);
                if (fileStream.Length > MaximumVideoBytes)
                {
                    throw new UploadRejectedException($"{fileName} is over {MaximumVideoBytes / 1024 / 1024 / 1024} GB.");
                }
            }

            var videoInfo = await Media.VideoReader.ProbeAsync(videoPath, cancellationToken);
            var frameCount = Math.Clamp((int)(videoInfo.DurationSeconds / 2), 1, VideoFrameCount);
            var frameTimes = Media.VideoReader.SpreadTimes(0, videoInfo.DurationSeconds, frameCount);
            var frames = await Media.VideoReader.ExtractFramesAsync(videoPath, frameTimes, cancellationToken);
            var frameIds = new List<string>();
            foreach (var frame in frames)
            {
                var frameRecord = await SaveImageAsync($"{Path.GetFileNameWithoutExtension(fileName)} at {Media.VideoInfo.FormatTime(frame.Seconds).Replace(':', '-')}.jpg", frame.JpegBytes, cancellationToken);
                frameIds.Add(frameRecord.Id);
            }

            string? transcript;
            try
            {
                transcript = await Media.VideoReader.TranscribeAsync(videoPath, videoInfo, cancellationToken);
            }
            catch (Media.VideoReadException exception)
            {
                transcript = $"(no transcript: {exception.Message})";
            }

            var videoText = $"Video {fileName}: {videoInfo.Describe()}." + (transcript is null ? "" : $"\nTranscript of its sound:\n{transcript}");
            await File.WriteAllTextAsync(Path.Combine(uploadFolder, VideoTextFileName), videoText, cancellationToken);
            var mediaType = "video/" + Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
            var videoRecord = new UploadRecord(uploadId, fileName, videoText.Length, (int)Math.Ceiling(videoText.Length * TokensPerCharacter), DateTimeOffset.Now, VideoKind, mediaType, frameIds, frames.Select(frame => frame.Seconds).ToList());
            await File.WriteAllTextAsync(Path.Combine(uploadFolder, MetadataFileName), JsonSerializer.Serialize(videoRecord, MetadataJsonOptions), cancellationToken);
            return videoRecord;
        }
        catch (Media.VideoReadException exception)
        {
            Directory.Delete(uploadFolder, recursive: true);
            throw new UploadRejectedException($"Closure can't read {fileName}: {exception.Message}");
        }
        catch
        {
            Directory.Delete(uploadFolder, recursive: true);
            throw;
        }
    }

    private UploadRecord? ReadRecord(string uploadId)
    {
        if (string.IsNullOrEmpty(uploadId) || !UploadIdPattern().IsMatch(uploadId))
        {
            return null;
        }

        var metadataPath = Path.Combine(uploadsFolder, uploadId, MetadataFileName);
        return File.Exists(metadataPath) ? JsonSerializer.Deserialize<UploadRecord>(File.ReadAllText(metadataPath), MetadataJsonOptions) : null;
    }

    public static bool IsImage(UploadRecord record)
    {
        return record.Kind == ImageKind && record.MediaType is not null;
    }

    private async Task StoreAsync(UploadRecord record, byte[] fileBytes, CancellationToken cancellationToken)
    {
        var uploadFolder = Path.Combine(uploadsFolder, record.Id);
        Directory.CreateDirectory(uploadFolder);
        await File.WriteAllBytesAsync(Path.Combine(uploadFolder, record.FileName), fileBytes, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(uploadFolder, MetadataFileName), JsonSerializer.Serialize(record, MetadataJsonOptions), cancellationToken);
    }

    /// <summary>
    /// Keeps only the name part and replaces characters Windows doesn't allow in file names.
    /// </summary>
    private static string MakeSafeFileName(string originalFileName)
    {
        var nameOnly = Path.GetFileName(originalFileName);
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var safeCharacters = nameOnly
            .Select(character => invalidCharacters.Contains(character) ? '_' : character)
            .ToArray();
        var safeName = new string(safeCharacters).Trim();
        return safeName.Length == 0 || safeName == MetadataFileName ? "file.txt" : safeName;
    }

    [GeneratedRegex("^[a-f0-9]{12}$")]
    private static partial Regex UploadIdPattern();
}
