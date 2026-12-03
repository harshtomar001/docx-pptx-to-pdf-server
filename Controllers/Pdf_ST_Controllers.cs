using Microsoft.AspNetCore.Mvc;
using PdfStudioApi.ConversionService;

namespace PdfStudioApi.Controllers
{
    [ApiController]
    [Route("[controller]")]
    public class PDFStudioController : ControllerBase
    {
        private readonly IConversionService _conversionService;

        public PDFStudioController(IConversionService conversionService)
        {
            _conversionService = conversionService;
        }

        [HttpGet("hello")]
        public IActionResult Hello()
        {
            return Ok("API is running");
        }

        private static readonly SemaphoreSlim _conversionLock = new SemaphoreSlim(1, 1);

        [RequestSizeLimit(600 * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 600 * 1024 * 1024)]
        [HttpPost("pptx-to-pdf")]
        public async Task<IActionResult> ConvertPptxToPdf(IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No file received");

            string extension = Path.GetExtension(file.FileName).ToLower();

            if (extension != ".pptx" && extension != ".ppt")
                return BadRequest("Only PPT/PPTX files are allowed");

            Directory.CreateDirectory("uploadPPT");
            Directory.CreateDirectory("convertedPDF");

            string pptName = Path.GetFileNameWithoutExtension(file.FileName);
            string uniqueName = Guid.NewGuid().ToString() + extension;

            string inputPath = Path.GetFullPath(Path.Combine("uploadPPT", uniqueName));

            await using (var stream = new FileStream(inputPath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            string outputPath;
            await _conversionLock.WaitAsync();

            try
            {
                Console.WriteLine("LibreOffice is called");

                outputPath = await _conversionService.ConvertPptxToPdfAsync(inputPath);

                Console.WriteLine("LibreOffice is finished");
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);

                if (System.IO.File.Exists(inputPath))
                    System.IO.File.Delete(inputPath);

                return StatusCode(500, "PDF conversion failed: " + ex.Message);
            }
            finally
            {
                _conversionLock.Release();
            }

            Response.OnCompleted(() =>
            {
                try
                {
                    if (System.IO.File.Exists(inputPath))
                        System.IO.File.Delete(inputPath);

                    if (System.IO.File.Exists(outputPath))
                        System.IO.File.Delete(outputPath);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                }

                return Task.CompletedTask;
            });

            return PhysicalFile(
                Path.GetFullPath(outputPath),
                "application/pdf",
                pptName + ".pdf"
            );
        }

        [RequestSizeLimit(600 * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 600 * 1024 * 1024)]
        [HttpPost("docx-to-pdf")]
        public async Task<IActionResult> ConvertDocxToPdf(IFormFile file)
        {
            return Ok("success");
        }
    }
}
