using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wow.Cloud;
using Wow.Core.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Infrastructure.Accounts;

internal sealed class CloudPlanConflict(string code) : InvalidOperationException(code switch
{
    "name_exists" => "已有同名云端方案，请更改名称或选择更新已有方案。",
    "schema_changed" => "云端配置格式已经更新，请升级客户端后再保存。",
    _ => "云端方案已被修改。当前编辑内容仍保留，请重新载入核对后再保存。"
});

internal sealed record CloudPlanLoad(CloudPlanDocument Document, CloudPlanSettings Settings, bool FromCache, DateTimeOffset DownloadedAt);

internal sealed class CloudPlanClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _cacheRoot;
    private readonly string? _url;
    private readonly string? _token;

    public CloudPlanClient(WowDataPaths paths, WowServiceEnvironment environment, HttpMessageHandler? handler = null)
    {
        _cacheRoot = Path.Combine(paths.Config, "cloud-cache");
        _url = environment.CloudUrl;
        _token = environment.CloudToken;
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = Address?.IsLoopback != true
        })
        {
            Timeout = TimeSpan.FromSeconds(5),
            MaxResponseContentBufferSize = CloudPlanProtocol.MaximumRequestBytes + 4096
        };
    }

    public bool IsConfigured => Address is not null && !string.IsNullOrWhiteSpace(_token);

    public CloudPlanBinding Bind(Guid id) => new(id, RequireAddress().AbsoluteUri);

    public bool IsCurrentServer(CloudPlanBinding binding) =>
        string.Equals(Address?.AbsoluteUri, binding.Server, StringComparison.Ordinal);

    public Task<CloudPlanInfo[]> ListAsync(CancellationToken token = default) =>
        SendAsync<CloudPlanInfo[]>(HttpMethod.Get, CloudPlanProtocol.Path, null, token);

    public async Task<(CloudPlanInfo[] Plans, bool FromCache)> ListForSelectionAsync(CloudPlanBinding? fallback)
    {
        try { return (await ListAsync().ConfigureAwait(false), false); }
        catch (CloudUnavailable) when (fallback is not null && IsCurrentServer(fallback))
        {
            var cached = await ReadCacheAsync(CachePath(fallback), fallback.Id, CancellationToken.None).ConfigureAwait(false);
            if (cached is null) throw;
            return ([cached.Document.Info], true);
        }
    }

    public Task<CloudPlanInfo[]> HistoryAsync(Guid id, CancellationToken token = default) =>
        SendAsync<CloudPlanInfo[]>(HttpMethod.Get, $"{CloudPlanProtocol.Path}/{id:D}/history", null, token);

    public Task<CloudPlanDocument> GetRevisionAsync(Guid id, long revision, CancellationToken token = default) =>
        SendAsync<CloudPlanDocument>(HttpMethod.Get, $"{CloudPlanProtocol.Path}/{id:D}/history/{revision}", null, token);

    public async Task<CloudPlanLoad> LoadAsync(CloudPlanBinding binding, bool allowCache, CancellationToken token = default)
    {
        if (!IsCurrentServer(binding))
            throw new InvalidOperationException("此账号绑定了其他云端库，请设置原服务器地址或重新选择方案。");
        var path = CachePath(binding);
        CloudPlanDocument document;
        try
        {
            document = await SendAsync<CloudPlanDocument>(HttpMethod.Get, $"{CloudPlanProtocol.Path}/{binding.Id:D}", null, token)
                .ConfigureAwait(false);
        }
        catch (CloudUnavailable) when (allowCache)
        {
            var cached = await ReadCacheAsync(path, binding.Id, token).ConfigureAwait(false);
            if (cached is null) throw new IOException("云端配置服务暂不可用，且此方案暂无已同步的缓存。");
            return new(cached.Document, CloudPlanSettings.Read(cached.Document), true, cached.DownloadedAt);
        }
        ValidateDocument(document, binding.Id);
        var settings = CloudPlanSettings.Read(document);
        var downloaded = DateTimeOffset.UtcNow;
        // Different workers can refresh the same plan concurrently. Keep the highest complete revision.
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        var previous = await ReadCacheAsync(path, binding.Id, token).ConfigureAwait(false);
        if (previous is not null && previous.Document.Info.Revision > document.Info.Revision)
            return new(previous.Document, CloudPlanSettings.Read(previous.Document), false, previous.DownloadedAt);
        await AtomicJsonFile.WriteAsync(path, new CachedPlan(document, downloaded), CloudPlanSettings.Json, token).ConfigureAwait(false);
        return new(document, settings, false, downloaded);
    }

    public async Task<CloudPlanDocument> SaveAsync(Guid id, long expectedRevision, string name, CloudPlanSettings value,
        CancellationToken token = default)
    {
        var normalized = AccountScheme.NormalizeName(name);
        if (normalized.Length == 0) throw new ArgumentException("请填写云端方案名称。");
        return await WriteAsync(id, new(Guid.NewGuid(), expectedRevision, normalized, CloudPlanSettings.SchemaVersion, value.ToJson()), token)
            .ConfigureAwait(false);
    }

    public async Task<CloudPlanDocument?> ReadDraftAsync(CloudPlanBinding binding)
    {
        if (!IsCurrentServer(binding)) throw new InvalidOperationException("草稿属于其他云端库。");
        return (await ReadCacheAsync(CachePath(binding) + ".draft", binding.Id, CancellationToken.None)
            .ConfigureAwait(false))?.Document;
    }

    public async Task SaveDraftAsync(CloudPlanDocument draft)
    {
        var path = CachePath(Bind(draft.Info.Id)) + ".draft";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, CancellationToken.None).ConfigureAwait(false);
        await AtomicJsonFile.WriteAsync(path, new CachedPlan(draft, DateTimeOffset.UtcNow), CloudPlanSettings.Json)
            .ConfigureAwait(false);
    }

    public async Task ClearDraftAsync(CloudPlanDocument previous)
    {
        var path = CachePath(Bind(previous.Info.Id)) + ".draft";
        if (!Directory.Exists(Path.GetDirectoryName(path))) return;
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, CancellationToken.None).ConfigureAwait(false);
        var saved = await ReadCacheAsync(path, previous.Info.Id, CancellationToken.None).ConfigureAwait(false);
        if (saved?.Document.Info == previous.Info && saved.Document.Settings.GetRawText() == previous.Settings.GetRawText())
            File.Delete(path);
    }

    public Task<CloudPlanDocument> RestoreAsync(CloudPlanDocument current, CloudPlanDocument previous,
        CancellationToken token = default)
    {
        if (current.Info.Id != previous.Info.Id) throw new ArgumentException("历史版本属于其他云端方案。");
        if (current.Info.SchemaVersion != previous.Info.SchemaVersion)
            throw new InvalidOperationException("历史方案的配置结构不同，请用支持迁移的客户端恢复。");
        _ = CloudPlanSettings.Read(current, forEditing: true);
        _ = CloudPlanSettings.Read(previous);
        return WriteAsync(current.Info.Id, new(Guid.NewGuid(), current.Info.Revision, current.Info.Name,
            current.Info.SchemaVersion, previous.Settings), token);
    }

    private async Task<CloudPlanDocument> WriteAsync(Guid id, CloudPlanWrite value, CancellationToken token)
    {
        var path = $"{CloudPlanProtocol.Path}/{id:D}";
        CloudPlanDocument saved;
        try { saved = await SendAsync<CloudPlanDocument>(HttpMethod.Put, path, value, token).ConfigureAwait(false); }
        catch (CloudUnavailable) when (!token.IsCancellationRequested)
        {
            // A response can get lost after a durable commit. The operation ID makes this retry safe.
            saved = await SendAsync<CloudPlanDocument>(HttpMethod.Put, path, value, token).ConfigureAwait(false);
        }
        ValidateDocument(saved, id);
        return saved;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, CloudPlanWrite? value, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, new Uri(RequireAddress(), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (value is not null) request.Content = JsonContent.Create(value, options: CloudPlanSettings.Json);
        try
        {
            using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var error = await response.Content.ReadFromJsonAsync<ConflictResponse>(cancellationToken: token).ConfigureAwait(false);
                throw new CloudPlanConflict(error?.Error ?? "");
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException("云端配置服务拒绝访问，请检查客户端令牌和 HTTPS 配置。");
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException("找不到云端方案或配置接口，请刷新列表并检查服务器地址。");
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
                throw new CloudUnavailable();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"云端配置请求被拒绝（HTTP {(int)response.StatusCode}）。");
            return await response.Content.ReadFromJsonAsync<T>(CloudPlanSettings.Json, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("云端配置服务返回空数据。");
        }
        catch (HttpRequestException error) { throw new CloudUnavailable(error); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested) { throw new CloudUnavailable(error); }
        catch (JsonException error) { throw new InvalidDataException("云端配置服务返回的格式无效。", error); }
    }

    private async Task<CachedPlan?> ReadCacheAsync(string path, Guid id, CancellationToken token)
    {
        if (!AtomicJsonFile.Exists(path)) return null;
        try
        {
            await using var stream = AtomicJsonFile.OpenRead(path);
            var cached = await JsonSerializer.DeserializeAsync<CachedPlan>(stream, CloudPlanSettings.Json, token)
                .ConfigureAwait(false);
            if (cached is null) return null;
            ValidateDocument(cached.Document, id);
            return cached;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException) { return null; }
    }

    private static void ValidateDocument(CloudPlanDocument? document, Guid id)
    {
        if (document?.Info is null || document.Info.Id != id || document.Info.Revision < 1)
            throw new InvalidDataException("云端方案标识或版本无效。");
    }

    private string CachePath(CloudPlanBinding binding)
    {
        var server = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding.Server)));
        return Path.Combine(_cacheRoot, server, binding.Id.ToString("N") + ".json");
    }

    private Uri? Address => Uri.TryCreate((_url ?? "").TrimEnd('/') + "/", UriKind.Absolute, out var address) &&
        (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp && address.IsLoopback) &&
        address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0 ? address : null;

    private Uri RequireAddress() => IsConfigured ? Address! :
        throw new InvalidOperationException("请先配置 WOWWOW_CLOUD_URL 和 WOWWOW_CLOUD_TOKEN。");

    public void Dispose() => _http.Dispose();

    private sealed record CachedPlan(CloudPlanDocument Document, DateTimeOffset DownloadedAt);
    private sealed record ConflictResponse(string Error);
    private sealed class CloudUnavailable(Exception? cause = null) : IOException("云端配置服务暂不可用。", cause);
}
