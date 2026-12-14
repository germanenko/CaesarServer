using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using planner_client_package.Entities;
using planner_file_service.Core;
using planner_file_service.Core.IService;
using planner_server_package.Events.Enums;
using planner_server_package.RabbitMQ;
using Swashbuckle.AspNetCore.Annotations;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace planner_file_service.Api.Controllers
{
    [ApiController]
    [Route("api/design")]
    public class DesignController : ControllerBase
    {
        private readonly IFileUploaderService _fileUploaderService;
        private readonly IPublisherService _publisherService;
        private readonly IJwtService _jwtService;
        private readonly ILogger<DesignController> _logger;

        private readonly string _storagePath;

        public DesignController(
            IFileUploaderService fileUploaderService,
            IPublisherService notifyService,
            IJwtService jwtService,
            ILogger<DesignController> logger)
        {
            _fileUploaderService = fileUploaderService;
            _publisherService = notifyService;
            _jwtService = jwtService;
            _logger = logger;
            _storagePath = Constants.LocalPathToStorages;
        }

        [HttpGet("themes/metadata")]
        [SwaggerOperation(Summary = "Получение метаданных тем", Description = "Возвращает список всех тем с прямыми ссылками и хэшами")]
        [SwaggerResponse(StatusCodes.Status200OK, "Метаданные получены", Type = typeof(ThemesMetadataResponse))]
        [SwaggerResponse(StatusCodes.Status404NotFound, "Темы не найдены")]
        public async Task<ActionResult<ThemesMetadataResponse>> GetThemesMetadata()
        {
            if (!Directory.Exists(_storagePath))
                return NotFound(new { error = "Storage directory not found" });

            // Ищем все файлы тем
            var themeFiles = Directory.GetFiles(_storagePath, "*.flat.json");

            if (themeFiles.Length == 0)
                return NotFound(new { error = "No theme files found" });

            var filesMetadata = new List<FileMetadata>();
            var baseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";

            foreach (var filePath in themeFiles)
            {
                var fileName = Path.GetFileName(filePath);
                var fileInfo = new FileInfo(filePath);

                // Вычисляем MD5 хэш файла
                string md5Hash = await CalculateMD5Async(filePath);

                filesMetadata.Add(new FileMetadata(
                    Id: Path.GetFileNameWithoutExtension(fileName).Replace("theme-", ""),
                    Name: fileName,
                    Url: $"{baseUrl}/api/themes/download/{Uri.EscapeDataString(fileName)}",
                    Md5: md5Hash,
                    Size: fileInfo.Length,
                    LastModified: fileInfo.LastWriteTimeUtc
                ));
            }

            return Ok(new ThemesMetadataResponse(
                TotalFiles: filesMetadata.Count,
                Files: filesMetadata,
                GeneratedAt: DateTime.UtcNow,
                Version: "1.0.0"
            ));
        }

        [HttpGet("download/{fileName}")]
        [SwaggerOperation(Summary = "Скачивание темы", Description = "Скачивает конкретный файл темы")]
        [SwaggerResponse(StatusCodes.Status200OK, "Файл скачан", Type = typeof(FileStreamResult))]
        [SwaggerResponse(StatusCodes.Status404NotFound, "Файл не найден")]
        public async Task<IActionResult> DownloadTheme(string fileName)
        {
            // Защита от path traversal атак
            fileName = Path.GetFileName(fileName);
            var filePath = Path.Combine(_storagePath, fileName);

            if (!System.IO.File.Exists(filePath))
                return NotFound(new { error = "File not found" });

            var fileInfo = new FileInfo(filePath);

            // Поддержка частичной загрузки (Range)
            Response.Headers.Add("Accept-Ranges", "bytes");
            Response.Headers.Add("Content-MD5", Convert.ToBase64String(await CalculateMD5BytesAsync(filePath)));

            return File(
                System.IO.File.OpenRead(filePath),
                "application/json",
                fileName,
                true // enable range processing
            );
        }

        [HttpGet("download-all")]
        [SwaggerOperation(Summary = "Скачивание всех тем архивом", Description = "Скачивает все темы одним ZIP архивом")]
        [SwaggerResponse(StatusCodes.Status200OK, "Архив скачан", Type = typeof(FileStreamResult))]
        public async Task<IActionResult> DownloadAllThemes()
        {
            var totalSw = Stopwatch.StartNew();
            var sw = Stopwatch.StartNew();

            var themeFiles = Directory.GetFiles(_storagePath, "*.flat.json");
            _logger.LogInformation("GetFiles: {Elapsed}ms, files: {Count}", sw.ElapsedMilliseconds, themeFiles.Length);
            sw.Restart();

            if (themeFiles.Length == 0)
                return NotFound(new { error = "No theme files found" });

            var versionParts = themeFiles
                .OrderBy(f => f)
                .Select(f => new FileInfo(f))
                .Select(fi => $"{fi.Name}:{fi.LastWriteTimeUtc.Ticks}:{fi.Length}");

            var hash = ComputeHash(string.Join("|", versionParts));
            var etag = $"\"{hash}\"";
            _logger.LogInformation("ComputeHash: {Elapsed}ms, ETag: {ETag}", sw.ElapsedMilliseconds, etag);
            sw.Restart();

            var ifNoneMatch = Request.Headers.IfNoneMatch.ToString();
            if (!string.IsNullOrEmpty(ifNoneMatch) &&
                ifNoneMatch.Split(',').Any(t => t.Trim() == etag || t.Trim() == "*"))
            {
                _logger.LogInformation("304 Not Modified, total: {Elapsed}ms", totalSw.ElapsedMilliseconds);
                return StatusCode(StatusCodes.Status304NotModified);
            }

            var memoryStream = new MemoryStream();

            using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, true))
            {
                foreach (var filePath in themeFiles)
                {
                    var fileName = Path.GetFileName(filePath);
                    var entry = archive.CreateEntry(fileName);

                    using (var entryStream = entry.Open())
                    using (var fileStream = System.IO.File.OpenRead(filePath))
                    {
                        await fileStream.CopyToAsync(entryStream);
                    }
                }
            }
            _logger.LogInformation("BuildZip: {Elapsed}ms", sw.ElapsedMilliseconds);
            sw.Restart();

            var zipBytes = memoryStream.ToArray();
            _logger.LogInformation("ToArray: {Elapsed}ms, size: {Size}", sw.ElapsedMilliseconds, zipBytes.Length);
            sw.Restart();

            // Проверка — только для диагностики, в проде можно убрать
            using (var check = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read))
            {
                _logger.LogInformation("VerifyZip: {Elapsed}ms, entries: {Count}", sw.ElapsedMilliseconds, check.Entries.Count);
            }

            string filename = $"themes_{DateTime.Now:yyyyMMdd_HHmmss}.zip";

            Response.Headers.ETag = etag;
            Response.Headers.CacheControl = "no-cache";

            _logger.LogInformation("Total before return: {Elapsed}ms", totalSw.ElapsedMilliseconds);

            return File(zipBytes, "application/zip", filename);
        }


        private static string ComputeHash(string input)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(bytes);
        }


        private async Task<string> CalculateMD5Async(string filePath)
        {
            using (var md5 = MD5.Create())
            using (var stream = System.IO.File.OpenRead(filePath))
            {
                var hash = await md5.ComputeHashAsync(stream);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private async Task<byte[]> CalculateMD5BytesAsync(string filePath)
        {
            using (var md5 = MD5.Create())
            using (var stream = System.IO.File.OpenRead(filePath))
            {
                return await md5.ComputeHashAsync(stream);
            }
        }
    }
}