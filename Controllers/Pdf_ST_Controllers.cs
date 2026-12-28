using Microsoft.AspNetCore.Mvc;
using PdfStudioApi.ConversionService;
using System.Diagnostics;
using PdfStudioApi.Configuration;
using PdfStudioApi.Storage;
using PdfStudioApi.Validation;
using Microsoft.AspNetCore.RateLimiting;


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
        private readonly ActiveFileRegistry _activeFileRegistry;
        private readonly DocumentFileValidator _documentFileValidator;
        private readonly UploadLimitsOptions _uploadLimits;

        public PDFStudioController(IConversionService conversionService,
            ILogger<PDFStudioController> logger,
            PresentationFileValidator fileValidator,
            StoragePaths storagePaths,
            ActiveFileRegistry activeFileRegistry,
            DocumentFileValidator documentFileValidator,
            UploadLimitsOptions uploadLimits)
        {

            _conversionService = conversionService;
            _logger = logger;
            _fileValidator = fileValidator;
            _storagePaths = storagePaths;
            _activeFileRegistry = activeFileRegistry;
            _documentFileValidator = documentFileValidator;
            _uploadLimits = uploadLimits;

        }

        [HttpGet("hello")]
        public IActionResult Hello()
        {
            return Ok("API is running");
        }


        [EnableRateLimiting("conversion")]
        [HttpPost("pptx-to-pdf")]
        public async Task<IActionResult> ConvertPptxToPdf(
            IFormFile file,
            CancellationToken cancellationToken
            )
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file received");

            if (file.Length > _uploadLimits.MaxFileSizeBytes)
            {
                return PayloadTooLargeProblem();
            }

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

            IDisposable? inputOwnership = null;

            IDisposable? outputOwnership = null;

            bool ownershipTransferredToResponse = false;

            var stopwatch = Stopwatch.StartNew();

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

            inputOwnership = _activeFileRegistry.RegisterActiveFile(inputPath);

            try
            {
                // Save uploaded file.
                await using (var stream = new FileStream(
                                 inputPath,
                                 FileMode.Create,
                                 FileAccess.Write,
                                 FileShare.None,
                                 81920,
                                 FileOptions.Asynchronous))
                {
                    await file.CopyToAsync(stream, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Validate the saved presentation before acquiring conversion access.
                var validationResult = _fileValidator.Validate(inputPath, extension);

                cancellationToken.ThrowIfCancellationRequested();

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

                _logger.LogInformation(
                    "Document conversion started. RequestId: {RequestId}, FileSizeBytes: {FileSizeBytes}, Extension: {Extension}",
                    requestId,
                    file.Length,
                    extension
                );



                    string expectedOutputPath = Path.Combine(

                        _storagePaths.ConvertedDirectory,

                        Path.GetFileNameWithoutExtension(inputPath) + ".pdf"

                    );

                    outputOwnership = _activeFileRegistry.RegisterActiveFile(expectedOutputPath);

                    outputPath = await _conversionService.ConvertPptxToPdfAsync(inputPath, cancellationToken);

                    stopwatch.Stop();

                    _logger.LogInformation(
                        "Document conversion completed. RequestId: {RequestId}, DurationMs: {DurationMs}",
                        requestId,
                        stopwatch.ElapsedMilliseconds
                    );



                // Register cleanup after the response completes.
                Response.OnCompleted(() =>
                {
                    try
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
                    }
                    finally
                    {
                        // Release ownership only after response streaming has completed.
                        outputOwnership?.Dispose();
                        inputOwnership?.Dispose();
                    }

                    return Task.CompletedTask;
                });

                ownershipTransferredToResponse = true;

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

                // If ownership was not transferred to Response.OnCompleted,
                // release it here to prevent ownership leaks.
                if (!ownershipTransferredToResponse)
                {
                    outputOwnership?.Dispose();
                    inputOwnership?.Dispose();
                }
            }
        }


        [EnableRateLimiting("conversion")]
        [HttpPost("docx-to-pdf")]
        public async Task<IActionResult> ConvertDocxToPdf(
            IFormFile file,
            CancellationToken cancellationToken)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file received.");

            if (file.Length > _uploadLimits.MaxFileSizeBytes)
            {
                return PayloadTooLargeProblem();
            }

            string extension =
                Path.GetExtension(file.FileName).ToLowerInvariant();

            if (extension != ".doc" && extension != ".docx")
                return BadRequest("Only DOC/DOCX files are allowed.");

            string documentName =
                Path.GetFileNameWithoutExtension(file.FileName);

            string uniqueName = $"{Guid.NewGuid():D}{extension}";

            string inputPath = Path.Combine(
                _storagePaths.DocumentUploadDirectory,
                uniqueName);

            string? outputPath = null;

            IDisposable? inputOwnership = null;
            IDisposable? outputOwnership = null;

            bool ownershipTransferredToResponse = false;

            var stopwatch = Stopwatch.StartNew();

            string requestId =
                Activity.Current?.TraceId.ToString()
                ?? HttpContext.TraceIdentifier;

            void TryDeleteTemporaryFile(
                string path,
                string logMessage)
            {
                try
                {
                    if (System.IO.File.Exists(path))
                        System.IO.File.Delete(path);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "{Message} RequestId: {RequestId}",
                        logMessage,
                        requestId);
                }
            }

            inputOwnership =
                _activeFileRegistry.RegisterActiveFile(inputPath);

            try
            {
                // Save the uploaded document.
                await using (var stream = new FileStream(
                    inputPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    FileOptions.Asynchronous))
                {
                    await file.CopyToAsync(stream, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Validate DOC/DOCX before conversion.
                var validationResult =
                    _documentFileValidator.Validate(inputPath, extension);

                cancellationToken.ThrowIfCancellationRequested();

                if (!validationResult.IsValid)
                {
                    _logger.LogWarning(
                        "Document validation failed. RequestId: {RequestId}, Extension: {Extension}, Reason: {Reason}",
                        requestId,
                        extension,
                        validationResult.ErrorMessage);

                    TryDeleteTemporaryFile(
                        inputPath,
                        "Failed to clean invalid document upload.");

                    return BadRequest(
                        validationResult.ErrorMessage
                        ?? "The uploaded document is invalid.");
                }

                _logger.LogInformation(
                    "Document conversion started. RequestId: {RequestId}, FileSizeBytes: {FileSizeBytes}, Extension: {Extension}",
                    requestId,
                    file.Length,
                    extension);

                // Register ownership of the expected output before conversion.
                string expectedOutputPath = Path.Combine(
                    _storagePaths.ConvertedDirectory,
                    Path.GetFileNameWithoutExtension(inputPath) + ".pdf");

                outputOwnership =
                    _activeFileRegistry.RegisterActiveFile(expectedOutputPath);

                // Convert DOC/DOCX to PDF via LibreOffice.
                outputPath =
                    await _conversionService.ConvertDocxToPdfAsync(
                        inputPath,
                        cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                stopwatch.Stop();

                _logger.LogInformation(
                    "Document conversion completed. RequestId: {RequestId}, DurationMs: {DurationMs}",
                    requestId,
                    stopwatch.ElapsedMilliseconds);

                // Transfer cleanup responsibility to response completion.
                Response.OnCompleted(() =>
                {
                    try
                    {
                        TryDeleteTemporaryFile(
                            inputPath,
                            "Failed to clean document upload after response.");

                        if (!string.IsNullOrEmpty(outputPath))
                        {
                            TryDeleteTemporaryFile(
                                outputPath,
                                "Failed to clean converted PDF after response.");
                        }
                    }
                    finally
                    {
                        outputOwnership?.Dispose();
                        inputOwnership?.Dispose();
                    }

                    return Task.CompletedTask;
                });

                ownershipTransferredToResponse = true;

                return PhysicalFile(
                    Path.GetFullPath(outputPath),
                    "application/pdf",
                    documentName + ".pdf");
            }
            catch
            {
                stopwatch.Stop();

                TryDeleteTemporaryFile(
                    inputPath,
                    "Failed to clean document upload after request failure.");

                if (!string.IsNullOrEmpty(outputPath))
                {
                    TryDeleteTemporaryFile(
                        outputPath,
                        "Failed to clean converted PDF after request failure.");
                }

                throw;
            }
            finally
            {
                if (!ownershipTransferredToResponse)
                {
                    outputOwnership?.Dispose();
                    inputOwnership?.Dispose();
                }
            }
        }
        private ObjectResult PayloadTooLargeProblem()
        {
            string traceId =
                Activity.Current?.TraceId.ToString()
                ?? HttpContext.TraceIdentifier;

            var problemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status413PayloadTooLarge,
                Title = "Uploaded file is too large.",
                Detail = $"The uploaded file exceeds the maximum allowed size of {_uploadLimits.MaxFileSizeBytes} bytes.",
                Extensions =
                {
                    ["traceId"] = traceId
                }
            };

            return StatusCode(StatusCodes.Status413PayloadTooLarge, problemDetails);
        }
    }
}
