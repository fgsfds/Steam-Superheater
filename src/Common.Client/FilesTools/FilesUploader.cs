using Api.Axiom.Interfaces;
using Common.Axiom;
using Microsoft.Extensions.Logging;

namespace Common.Client.FilesTools;

public sealed class FilesUploader
{
    private readonly ILogger _logger;
    private readonly IApiInterface _apiInterface;
    private readonly ProgressReport _progressReport;


    public FilesUploader(
        ILogger logger,
        IApiInterface apiInterface,
        ProgressReport progressReport
        )
    {
        _logger = logger;
        _apiInterface = apiInterface;
        _progressReport = progressReport;
    }


    /// <summary>
    /// Upload multiple files to S3
    /// </summary>
    /// <param name="folder">Destination folder in the bucket</param>
    /// <param name="files">List of paths to files</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="remoteFileName">File name on the s3 server</param>
    /// <returns>True if successfully uploaded</returns>
    public Task<Result> UploadFilesAsync(
        string folder,
        List<string> files,
        CancellationToken cancellationToken,
        string? remoteFileName = null
        )
    {
        return UploadFilesAsync(folder, files, cancellationToken, remoteFileName, null);
    }

    internal async Task<Result> UploadFilesAsync(
        string folder,
        List<string> files,
        CancellationToken cancellationToken,
        string? remoteFileName,
        string? workerReferer)
    {
        _logger.LogInformation($"Uploading {files.Count} file(s)");

        _progressReport.OperationMessage = "Uploading...";
        IProgress<float> progress = _progressReport.Progress;

        try
        {
            foreach (var file in files)
            {
                var fileName = remoteFileName ?? Path.GetFileName(file);
                var result = await _apiInterface.GetSignedUrlAsync(Path.Combine(folder, fileName)).ConfigureAwait(false);

                if (!result.IsSuccess)
                {
                    return new(result.ResultEnum, result.Message);
                }

                await using var fileStream = File.OpenRead(file);
                using StreamContent content = new(fileStream);

                _ = Task.Run(() => { TrackProgress(fileStream, progress); });

                using var handler = new HttpClientHandler { AllowAutoRedirect = workerReferer is null };
                using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                using var request = new HttpRequestMessage(HttpMethod.Put, result.ResultObject) { Content = content };
                if (workerReferer is not null)
                {
                    if (request.RequestUri?.Scheme != Uri.UriSchemeHttps ||
                        !request.Headers.TryAddWithoutValidation("Referer", workerReferer))
                    {
                        return new(ResultEnum.Error, "Could not configure the protected Worker upload.");
                    }
                }

                using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var errorMessage = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return new(ResultEnum.Error, errorMessage);
                }
            }
        }
        catch (TaskCanceledException)
        {
            _logger.LogInformation("Uploading cancelled");
            return new(ResultEnum.Error, "Uploading cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Error while uploading fix");
            return new(ResultEnum.Error, ex.Message);
        }
        finally
        {
            _progressReport.OperationMessage = string.Empty;
        }

        return new(ResultEnum.Success, string.Empty);
    }


    /// <summary>
    /// Report operation progress
    /// </summary>
    /// <param name="streamToTrack">Stream</param>
    /// <param name="progress">Progress</param>
    private static void TrackProgress(FileStream streamToTrack, IProgress<float> progress)
    {
        while (streamToTrack.CanSeek)
        {
            var pos = streamToTrack.Position / (float)streamToTrack.Length * 100;
            progress.Report(pos);

            Thread.Sleep(50);
        }
    }
}
