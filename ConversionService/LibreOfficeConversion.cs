using System.Diagnostics;
using PdfStudioApi.Configuration;

namespace PdfStudioApi.ConversionService;

public class LibreOfficeConversionService : IConversionService
{
    private readonly StoragePaths _storagePaths;

    public LibreOfficeConversionService(StoragePaths storagePaths)
    {
        _storagePaths = storagePaths;
    }

    public async Task<string> ConvertPptxToPdfAsync(
        string inputPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string outputFolder = _storagePaths.ConvertedDirectory;
        Directory.CreateDirectory(outputFolder);

        inputPath = Path.GetFullPath(inputPath);

        using var process = new Process();

        process.StartInfo.FileName =
            @"C:\Program Files\LibreOffice\program\soffice.com";

        process.StartInfo.Arguments =
            $"--headless --nologo --nofirststartwizard " +
            $"--convert-to pdf " +
            $"--outdir \"{outputFolder}\" " +
            $"\"{inputPath}\"";

        process.StartInfo.UseShellExecute = false;
        process.StartInfo.CreateNoWindow = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;

        process.Start();

        using var timeoutCts =
            new CancellationTokenSource(TimeSpan.FromMinutes(3));

        using var linkedCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutCts.Token
            );

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
            }
            catch
            {
                // Process may already have exited.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException(
                "LibreOffice timeout. Conversion took too long."
            );
        }

        string outputText = await process.StandardOutput.ReadToEndAsync();
        string errorText = await process.StandardError.ReadToEndAsync();

        // Console.WriteLine(outputText);
        Console.WriteLine(errorText);

        string fileNameWithoutExtension =
            Path.GetFileNameWithoutExtension(inputPath);

        string outputPdfPath =
            Path.Combine(outputFolder, fileNameWithoutExtension + ".pdf");

        if (!File.Exists(outputPdfPath))
        {
            throw new Exception("PDF conversion failed: " + errorText);
        }

        return outputPdfPath;
    }
}