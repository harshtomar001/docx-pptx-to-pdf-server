using Microsoft.AspNetCore.Mvc;
using PdfStudioApi.ConversionService;
using System.Diagnostics;
using PdfStudioApi.Configuration;
using PdfStudioApi.Validation;


namespace PdfStudioApi.Controllers
{
    [ApiController]
    [Route("[controller]")]
    public class PDFStudioController : ControllerBase
    {
        private readonly IConversionService _conversionService;
        private readonly ILogger<PDFStudioController> _logger;
        private readonly PresentationFileValidator _fileValidator;
        private readonly StoragePaths _storagePaths;

        public PDFStudioController(IConversionService conversionService,
            ILogger<PDFStudioController> logger,
            PresentationFileValidator fileValidator,
            StoragePaths storagePaths)
        {
            _conversionService = conversionService;
            _logger = logger;
            _fileValidator = fileValidator;
            _storagePaths = storagePaths;
        }

        [HttpGet("hello")]
        public IActionResult Hello()
        {
            return Ok("API is running");
        }
        private static readonly SemaphoreSlim _conversionLock = new SemaphoreSlim(1, 1);

        [HttpPost("pptx-to-pdf")]
        public async Task<IActionResult> ConvertPptxToPdf(IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file received");

            string extension = Path.GetExtension(file.FileName).ToLowerInvariant();

            if (extension != ".pptx" && extension != ".ppt")
                return BadRequest("Only PPT/PPTX files are allowed");

            string pptName = Path.GetFileNameWithoutExtension(file.FileName);
            string uniqueName = Guid.NewGuid().ToString() + extension;

            string inputPath = Path.Combine(
                _storagePaths.UploadDirectory,
                uniqueName
            );

            string? outputPath = null;

            var stopwatch = Stopwatch.StartNew();

            bool semaphoreAcquired = false;

            string requestId =
                Activity.Current?.TraceId.ToString() ?? HttpContext.TraceIdentifier;

            void TryDeleteTemporaryFile(string path, string logMessage)
            {
                try
                {
                    if (System.IO.File.Exists(path))
                    {
                        System.IO.File.Delete(path);
                    }
                }
                catch (Exception cleanupException)
                {
                    _logger.LogWarning(
                        cleanupException,
                        "{Message} RequestId: {RequestId}",
                        logMessage,
                        requestId
                    );
                }
            }

            try
            {
                // Save uploaded file.
                await using (var stream = new FileStream(inputPath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }
                // Validate the saved presentation before acquiring conversion access.
                var validationResult = _fileValidator.Validate(inputPath, extension);

                if (!validationResult.IsValid)
                {
                    stopwatch.Stop();

                    _logger.LogWarning(
                        "Presentation validation failed. RequestId: {RequestId}, Extension: {Extension}, Reason: {Reason}",
                        requestId,
                        extension,
                        validationResult.ErrorMessage
                    );

                    // Delete the rejected upload immediately.
                    TryDeleteTemporaryFile(
                        inputPath,
                        "Failed to clean up invalid uploaded presentation."
                    );

                    return BadRequest(
                        validationResult.ErrorMessage ?? "The uploaded presentation is invalid."
                    );
                }

                // Wait for conversion access.
                await _conversionLock.WaitAsync();
                semaphoreAcquired = true;

                _logger.LogInformation(
                    "Document conversion started. RequestId: {RequestId}, FileSizeBytes: {FileSizeBytes}, Extension: {Extension}",
                    requestId,
                    file.Length,
                    extension
                );

                try
                {
                    outputPath = await _conversionService.ConvertPptxToPdfAsync(inputPath);

                    stopwatch.Stop();

                    _logger.LogInformation(
                        "Document conversion completed. RequestId: {RequestId}, DurationMs: {DurationMs}",
                        requestId,
                        stopwatch.ElapsedMilliseconds
                    );
                }
                finally
                {
                    if (semaphoreAcquired)
                    {
                        _conversionLock.Release();
                        semaphoreAcquired = false;
                    }
                }

                // Register cleanup after the response completes.
                Response.OnCompleted(() =>
                {
                    TryDeleteTemporaryFile(
                        inputPath,
                        "Failed to clean up uploaded file after response completion."
                    );

                    if (!string.IsNullOrEmpty(outputPath))
                    {
                        TryDeleteTemporaryFile(
                            outputPath,
                            "Failed to clean up converted PDF after response completion."
                        );
                    }

                    return Task.CompletedTask;
                });

                return PhysicalFile(
                    Path.GetFullPath(outputPath),
                    "application/pdf",
                    pptName + ".pdf"
                );
            }
            catch
            {
                stopwatch.Stop();

                // Clean up uploaded file if any operation fails.
                TryDeleteTemporaryFile(
                    inputPath,
                    "Failed to clean up uploaded file after request failure."
                );

                // Clean up generated PDF if conversion already produced one.
                if (!string.IsNullOrEmpty(outputPath))
                {
                    TryDeleteTemporaryFile(
                        outputPath,
                        "Failed to clean up converted PDF after request failure."
                    );
                }

                throw;
            }
            finally
            {
                // Safety net: release only if acquisition succeeded.
                if (semaphoreAcquired)
                {
                    _conversionLock.Release();
                }
            }
        }
        [HttpPost("docx-to-pdf")]
        public async Task<IActionResult> ConvertDocxToPdf(IFormFile file)
        {
            return Ok("success");
        }
    }
}
