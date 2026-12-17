using System.Collections.Concurrent;
using System.Net.Http.Json;

namespace EasyExtractCrossPlatform.Services;

public interface IHakuSyncService
{
    Task SyncActivityAsync(string deviceId, HistoryEntry entry, CancellationToken cancellationToken = default);
}

public class HakuSyncService : IHakuSyncService
{
    private const string ApiBaseUrl = "https://easyextract.net/api/haku/v1/";
    private const string UserAgent = "EasyExtractCrossPlatform-SyncService";
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, Lazy<Task>> _inFlightSyncs = new(StringComparer.Ordinal);
    private readonly HakuAnonymousSessionTokenProvider _tokenProvider;

    public HakuSyncService() : this(CreateHttpClient())
    {
    }

    internal HakuSyncService(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

        if (_httpClient.BaseAddress is null)
            _httpClient.BaseAddress = new Uri(ApiBaseUrl);

        if (!_httpClient.DefaultRequestHeaders.UserAgent.Any())
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

        // The website proxy rejects header-less cross-site mutations; this
        // custom header (impossible to forge from a browser form without a
        // CORS preflight) marks requests as coming from a non-browser client.
        if (!_httpClient.DefaultRequestHeaders.Contains("X-Requested-With"))
            _httpClient.DefaultRequestHeaders.Add("X-Requested-With", "EasyExtractCrossPlatform");

        _tokenProvider = new HakuAnonymousSessionTokenProvider(_httpClient, "auth/anonymous-session",
            "dashboard:write");
    }

    public async Task SyncActivityAsync(string deviceId, HistoryEntry entry,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeDeviceId(deviceId, out var normalizedDeviceId))
            return;

        var dedupeKey = $"{normalizedDeviceId}:{entry.Id:D}";
        var lazyTask = new Lazy<Task>(
            () => SendSyncRequestAsync(normalizedDeviceId, entry),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var inFlightEntry = _inFlightSyncs.GetOrAdd(dedupeKey, lazyTask);
        var inFlightTask = inFlightEntry.Value;

        if (ReferenceEquals(inFlightEntry, lazyTask))
            _ = inFlightTask.ContinueWith(
                _ => _inFlightSyncs.TryRemove(new KeyValuePair<string, Lazy<Task>>(dedupeKey, inFlightEntry)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        try
        {
            await inFlightTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller canceled while a shared request may still be in-flight for other callers.
        }
    }

    private async Task SendSyncRequestAsync(string deviceId, HistoryEntry entry)
    {
        try
        {
            var authorizationHeader = await _tokenProvider
                .GetAuthorizationHeaderValueAsync(deviceId, CancellationToken.None)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(authorizationHeader))
                return;

            var payload = new SyncActivityRequest
            {
                Id = entry.Id,
                FileName = entry.FileName,
                FileSize = entry.FileSizeBytes,
                Status = entry.WasExtracted || entry.ExtractedFilesCount > 0 || entry.AssetsExtracted > 0
                    ? "Completed"
                    : "Failed",
                ExtractedFileCount = entry.ExtractedFilesCount,
                DurationMs = entry.ExtractionDurationMs,
                CreatedAt = entry.AddedUtc
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, "dashboard/activity");
            request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);
            request.Content = JsonContent.Create(payload);

            using var response = await _httpClient.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            // A warning stays in the local log only; a dashboard outage is not worth an error report.
            LoggingService.LogWarning("Syncing the extraction to the web dashboard failed.", ex);
        }
    }

    private static bool TryNormalizeDeviceId(string? deviceId, out string normalizedDeviceId)
    {
        if (Guid.TryParse(deviceId?.Trim(), out var parsedDeviceId))
        {
            normalizedDeviceId = parsedDeviceId.ToString("D");
            return true;
        }

        normalizedDeviceId = string.Empty;
        return false;
    }

    private static HttpClient CreateHttpClient()
    {
        var httpClient = new HttpClient
        {
            BaseAddress = new Uri(ApiBaseUrl),
            Timeout = TimeSpan.FromSeconds(10)
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return httpClient;
    }
}

public class SyncActivityRequest
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string Status { get; set; } = "UNKNOWN";
    public int ExtractedFileCount { get; set; }
    public double DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}