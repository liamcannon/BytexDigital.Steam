using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BytexDigital.Steam.ContentDelivery.Exceptions;

namespace BytexDigital.Steam.ContentDelivery.Models.Downloading
{
    public class LegacyDownloadHandler : IDownloadHandler
    {
        // One shared client for every download. No overall timeout, because a big file can legitimately take a long time.
        private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

        public string FileUrl { get; }
        public string FileName { get; }
        public string DownloadDirectory { get; protected set; } = null!;
        public Func<ManifestFile, bool> FileCondition { get; protected set; } = null!;
        public DownloadHandlerStateEnum State { get; protected set; }

        private readonly HttpClient _http;

        public LegacyDownloadHandler(string fileUrl, string fileName) : this(fileUrl, fileName, Http)
        {
        }

        // Lets tests supply a fake HTTP handler, so no real request is made
        internal LegacyDownloadHandler(string fileUrl, string fileName, HttpClient http)
        {
            FileUrl = fileUrl;
            FileName = fileName;
            _http = http;
            State = DownloadHandlerStateEnum.Created;
        }

        public double TotalProgress { get; private set; }
        public int TotalFileCount => 1;
        public ulong TotalFileSize { get; private set; }

        public event EventHandler<ManifestFile>? FileDownloaded;
        // Legacy HTTP downloads don't perform manifest-based verification.
        public event EventHandler<FileVerifiedArgs>? FileVerified
        {
            add { }
            remove { }
        }

        public event EventHandler<VerificationCompletedArgs>? VerificationCompleted
        {
            add { }
            remove { }
        }
        public event EventHandler<EventArgs>? DownloadComplete;

        public Task SetupAsync(string directory, Func<ManifestFile, bool> condition, CancellationToken cancellationToken = default)
        {
            if (State != DownloadHandlerStateEnum.Created)
            {
                throw new DownloadHandlerStateMismatchException(DownloadHandlerStateEnum.Created, State);
            }

            DownloadDirectory = directory;
            FileCondition = condition;

            State = DownloadHandlerStateEnum.Verified;

            return Task.CompletedTask;
        }

        public Task VerifyAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public async Task DownloadAsync(CancellationToken cancellationToken = default)
        {
            string? temporaryPath = null;

            try
            {
                if (State != DownloadHandlerStateEnum.Verified)
                {
                    throw new DownloadHandlerStateMismatchException(DownloadHandlerStateEnum.Verified, State);
                }

                State = DownloadHandlerStateEnum.Downloading;

                // A legacy download is one file, so the condition either lets it through or skips it
                var wanted = new ManifestFile(FileName, new List<ManifestFileChunkHeader>(), default, 0, Array.Empty<byte>());
                if (!FileCondition(wanted))
                {
                    TotalProgress = 1;
                    State = DownloadHandlerStateEnum.Downloaded;
                    _ = Task.Run(() => DownloadComplete?.Invoke(this, EventArgs.Empty));
                    return;
                }

                var destinationPath = DownloadPathHelper.GetSafePath(DownloadDirectory, FileName);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

                using var response = await _http
                    .GetAsync(FileUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength ?? 0;
                TotalFileSize = (ulong) total;

                // Keep the temporary file beside the destination so replacement stays on the same filesystem.
                var temporaryFilePath = Path.Combine(
                    Path.GetDirectoryName(destinationPath)!,
                    $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

                temporaryPath = temporaryFilePath;

                await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var target = new FileStream(temporaryFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    var buffer  = new byte[81920];
                    long written = 0;
                    int read;

                    while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        written += read;

                        if (total > 0)
                            TotalProgress = (double) written / total;
                    }

                    if (total == 0)
                        TotalFileSize = (ulong) written;
                }

                // Replace the destination only after the complete download has succeeded.
                File.Move(temporaryFilePath, destinationPath, overwrite: true);
                temporaryPath = null;

                TotalProgress = 1;
                State = DownloadHandlerStateEnum.Downloaded;

                var downloaded = new ManifestFile(
                    FileName,
                    new List<ManifestFileChunkHeader>(),
                    default,
                    TotalFileSize,
                    Array.Empty<byte>());

                _ = Task.Run(() => FileDownloaded?.Invoke(this, downloaded));
                _ = Task.Run(() => DownloadComplete?.Invoke(this, EventArgs.Empty));
            }
            catch
            {
                State = DownloadHandlerStateEnum.Failed;

                // Don't leave a half-written file behind
                if (temporaryPath != null)
                {
                    try
                    { File.Delete(temporaryPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { /* Could not clean up the temporary file. */ }
                }

                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            return new ValueTask(Task.CompletedTask);
        }

        public void Dispose()
        {
            DisposeAsync().GetAwaiter().GetResult();
            GC.SuppressFinalize(this);
        }
    }
}