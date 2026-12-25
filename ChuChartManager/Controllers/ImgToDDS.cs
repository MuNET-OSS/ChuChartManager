using System.Collections.Concurrent;
using BCnEncoder.Encoder;
using BCnEncoder.ImageSharp;
using BCnEncoder.Shared;
using Microsoft.AspNetCore.Mvc;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace ChuChartManager.Controllers;

[ApiController]
[Route("api/[controller]/[action]")]
public class ToolsController : ControllerBase
{
    // 仅允许预览通过原生文件选择框显式挑选的图片，避免任意本地路径读取
    private static readonly ConcurrentDictionary<string, byte> AllowedImagePaths = new(StringComparer.OrdinalIgnoreCase);

    public class ConvertImageToDdsRequest
    {
        public string SourcePath { get; set; } = "";
        public string? Format { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public bool GenerateMipMaps { get; set; }
    }

    public class ImageInfoResult
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public long FileSizeBytes { get; set; }
        public string Format { get; set; } = "";
    }

    [HttpPost]
    public ActionResult<string> OpenImageFileDialog()
    {
        string? selected = null;
        var thread = new Thread(() =>
        {
            using var dialog = new OpenFileDialog
            {
                Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*",
                Title = "选择图片文件",
                Multiselect = false,
            };
            if (dialog.ShowDialog() == DialogResult.OK)
                selected = dialog.FileName;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (!string.IsNullOrWhiteSpace(selected))
            AllowedImagePaths[Path.GetFullPath(selected)] = 0;

        return Ok(selected ?? "");
    }

    [HttpGet]
    public IActionResult PreviewImage([FromQuery] string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return NotFound();

        var fullPath = Path.GetFullPath(path);
        if (!AllowedImagePaths.ContainsKey(fullPath) || !System.IO.File.Exists(fullPath))
            return Forbid();

        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        var mime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            _ => "application/octet-stream",
        };
        return File(System.IO.File.ReadAllBytes(fullPath), mime);
    }

    [HttpGet]
    public ActionResult<ImageInfoResult> GetImageInfo([FromQuery] string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
            return BadRequest("源文件不存在");

        var info = SixLabors.ImageSharp.Image.Identify(path);
        if (info == null)
            return BadRequest("无法识别图片格式");

        var fileInfo = new FileInfo(path);
        return Ok(new ImageInfoResult
        {
            Width = info.Width,
            Height = info.Height,
            FileSizeBytes = fileInfo.Length,
            Format = info.Metadata.DecodedImageFormat?.Name ?? Path.GetExtension(path).TrimStart('.').ToUpperInvariant(),
        });
    }

    [HttpPost]
    public IActionResult ConvertImageToDds([FromBody] ConvertImageToDdsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SourcePath) || !System.IO.File.Exists(request.SourcePath))
            return BadRequest("源文件不存在");

        using var image = SixLabors.ImageSharp.Image.Load<Rgba32>(request.SourcePath);

        var width = request.Width ?? image.Width;
        var height = request.Height ?? image.Height;
        if (width != image.Width || height != image.Height)
            image.Mutate(x => x.Resize(width, height));

        var compressionFormat = request.Format?.ToLowerInvariant() switch
        {
            "bc3" => CompressionFormat.Bc3,
            "bc7" => CompressionFormat.Bc7,
            _ => CompressionFormat.Bc1,
        };

        var encoder = new BcEncoder(compressionFormat)
        {
            OutputOptions =
            {
                GenerateMipMaps = request.GenerateMipMaps,
                FileFormat = OutputFileFormat.Dds,
                Quality = CompressionQuality.BestQuality,
            },
        };

        var fileName = System.IO.Path.GetFileNameWithoutExtension(request.SourcePath) + ".dds";

        using var ms = new System.IO.MemoryStream();
        encoder.EncodeToStream(image, ms);

        return File(ms.ToArray(), "application/octet-stream", fileName);
    }
}
