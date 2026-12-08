using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Chat;
using Rhodes.Core.Media;
using Rhodes.Core.Workspace;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// Lets her look at images: workspace files (screenshots Shapto drops in, renders, sprites) or ones he attached.
    /// Each image is converted to a JPEG with ffmpeg and shown to her with the result, the same way read_video's stills are.
    /// A crop zooms into part of one image at full detail, for small text in a screenshot or one corner of a sprite.
    /// Reading only, so no approval. After alex's view_image and zoom_image (Apache-2.0).
    /// </summary>
    public sealed class ViewImageTool : ICoreTool
    {
        private const int MaximumImages = 4;
        private const int DefaultMaximumSide = 1280;
        private const int SmallestMaximumSide = 512;
        private const int LargestMaximumSide = 2048;
        private const long MaximumFileBytes = 40L * 1024 * 1024;

        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".tga", ".dds", ".ico", ".avif", ".heic",
        };

        private readonly WorkspaceFolder workspaceFolder;
        private readonly UploadStore uploadStore;
        private readonly ModelManager modelManager;

        public ViewImageTool(WorkspaceFolder workspaceFolder, UploadStore uploadStore, ModelManager modelManager)
        {
            this.workspaceFolder = workspaceFolder;
            this.uploadStore = uploadStore;
            this.modelManager = modelManager;
        }

        public string Name => "view_image";

        public string Description =>
            "Look at images: up to 4 workspace image files (png, jpg, webp, bmp, gif, tga, dds…), or one Shapto attached (upload_id). " +
            "You see them with the result. To read small text or check a detail, look at the whole image first, then call again with " +
            "crop to zoom into that part. Use this for any image instead of read_file, and never describe an image you haven't looked at.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["paths"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Workspace image files, e.g. [\"screenshots/error.png\"]. Up to 4." },
                ["upload_id"] = new JsonObject { ["type"] = "string", ["description"] = "Instead of paths: the upload id of an image Shapto attached, to zoom into it." },
                ["crop"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "Optional, with one image: the part to zoom into, as fractions of its width and height from the top left. {\"x\": 0.5, \"y\": 0, \"width\": 0.5, \"height\": 0.3} is the top of the right half.",
                    ["properties"] = new JsonObject
                    {
                        ["x"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                        ["y"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                        ["width"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.02, ["maximum"] = 1 },
                        ["height"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.02, ["maximum"] = 1 },
                    },
                },
                ["max_size"] = new JsonObject { ["type"] = "integer", ["minimum"] = SmallestMaximumSide, ["maximum"] = LargestMaximumSide, ["description"] = "Longest side in pixels she sees it at. Default 1280; bigger costs more context." },
            },
        };

        public static bool IsImageFile(string filePath) => ImageExtensions.Contains(Path.GetExtension(filePath));

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var images = FindImages(arguments);
            var crop = ReadCrop(arguments);
            if (crop is not null && images.Count > 1)
            {
                throw new ToolArgumentException("crop works on one image at a time. Look at them whole first, then zoom into one.");
            }

            if (!modelManager.VisionEnabled)
            {
                return "Error: the model you run on can't see images (no vision loaded), so nothing was shown. Say so plainly; don't guess or describe what might be in them.";
            }

            var maximumSide = ToolArguments.GetOptionalInteger(arguments, "max_size", DefaultMaximumSide, SmallestMaximumSide, LargestMaximumSide);
            var imageIds = new List<string>();
            var builder = new StringBuilder();
            foreach (var (fullPath, shownName) in images)
            {
                if (new FileInfo(fullPath).Length > MaximumFileBytes)
                {
                    builder.AppendLine($"- {shownName}: over {MaximumFileBytes / 1024 / 1024} MB, not shown.");
                    continue;
                }

                try
                {
                    var (jpegBytes, originalWidth, originalHeight) = await VideoReader.ExtractImageAsync(fullPath, crop, maximumSide, cancellationToken);
                    var stillName = Path.GetFileNameWithoutExtension(shownName) + (crop is null ? "" : " (zoomed)") + ".jpg";
                    var imageRecord = await uploadStore.SaveImageAsync(stillName, jpegBytes, cancellationToken);
                    imageIds.Add(imageRecord.Id);
                    var cropText = crop is { } region ? string.Create(CultureInfo.InvariantCulture, $", zoomed into x {region.X:0.##}–{region.X + region.Width:0.##}, y {region.Y:0.##}–{region.Y + region.Height:0.##}") : "";
                    builder.AppendLine($"- {shownName}: {originalWidth}×{originalHeight}{cropText}.");
                }
                catch (VideoReadException exception)
                {
                    builder.AppendLine($"- {shownName}: couldn't be opened ({exception.Message}).");
                }
            }

            if (imageIds.Count == 0)
            {
                return "Error: none of them could be shown:\n" + builder;
            }

            var header = imageIds.Count == 1 ? "Here is the image (it follows this result):" : $"Here are the {imageIds.Count} images, in this order (they follow this result):";
            return header + "\n" + builder + "Describe only what you can actually see; zoom in with crop if something is too small to read.\n" + ToolMarkers.Images(imageIds);
        }

        private List<(string FullPath, string ShownName)> FindImages(JsonElement arguments)
        {
            var uploadId = ToolArguments.GetOptionalString(arguments, "upload_id");
            if (!string.IsNullOrWhiteSpace(uploadId))
            {
                var uploadedPath = uploadStore.FindFilePath(uploadId.Trim());
                if (uploadedPath is null || !IsImageFile(uploadedPath))
                {
                    throw new ToolArgumentException($"There's no attached image with upload id \"{uploadId}\".");
                }

                return [(uploadedPath, Path.GetFileName(uploadedPath))];
            }

            var requestedPaths = ToolArguments.GetOptionalStringList(arguments, "paths").ToList();
            if (requestedPaths.Count == 0 && ToolArguments.GetOptionalString(arguments, "path") is { Length: > 0 } singlePath)
            {
                requestedPaths.Add(singlePath);
            }

            if (requestedPaths.Count == 0)
            {
                throw new ToolArgumentException("Give paths (workspace images) or upload_id (an attached image).");
            }

            if (requestedPaths.Count > MaximumImages)
            {
                throw new ToolArgumentException($"At most {MaximumImages} images per call; look at the rest in another call.");
            }

            var images = new List<(string FullPath, string ShownName)>();
            foreach (var requestedPath in requestedPaths)
            {
                var fullPath = workspaceFolder.Resolve(requestedPath);
                var shownPath = workspaceFolder.ToRelative(fullPath);
                if (!File.Exists(fullPath))
                {
                    throw new ToolArgumentException($"There's no file \"{shownPath}\" in the workspace. Use list_files to see what's there.");
                }

                if (!IsImageFile(fullPath))
                {
                    throw new ToolArgumentException($"{shownPath} isn't an image file. Use read_file for text, read_video for videos.");
                }

                images.Add((fullPath, shownPath));
            }

            return images;
        }

        private static (double X, double Y, double Width, double Height)? ReadCrop(JsonElement arguments)
        {
            if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("crop", out var cropElement) || cropElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            double ReadFraction(string name, double fallback) => cropElement.TryGetProperty(name, out var valueElement) && valueElement.ValueKind == JsonValueKind.Number ? valueElement.GetDouble() : fallback;
            var left = Math.Clamp(ReadFraction("x", 0), 0, 0.98);
            var top = Math.Clamp(ReadFraction("y", 0), 0, 0.98);
            var width = Math.Clamp(ReadFraction("width", 1 - left), 0.02, 1 - left);
            var height = Math.Clamp(ReadFraction("height", 1 - top), 0.02, 1 - top);
            return left == 0 && top == 0 && width >= 1 && height >= 1 ? null : (left, top, width, height);
        }
    }
}
