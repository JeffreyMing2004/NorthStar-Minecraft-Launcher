using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace NorthStar.Core;

public sealed record DownloadProgress(string Stage, long Completed = 0, long Total = 0);
public sealed record DownloadFile(string Url, string Path, string? Hash = null, long? Size = null, string Algorithm = "SHA1");

public sealed class Downloader : IDisposable
{
    private readonly HttpClient http;
    private readonly LauncherSettings settings;
    private TaskCompletionSource resumed = CompletedSignal();
    private static TaskCompletionSource CompletedSignal() { var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); signal.SetResult(); return signal; }
    public bool IsPaused => !resumed.Task.IsCompleted;
    public void Pause() { if (resumed.Task.IsCompleted) resumed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Resume() => resumed.TrySetResult();
    private Task WaitAsync(CancellationToken ct) => resumed.Task.WaitAsync(ct);
    public Downloader(LauncherSettings settings, HttpMessageHandler? handler = null)
    {
        this.settings = settings;
        http = handler is null ? new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.None }) : new HttpClient(handler);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NorthStar/0.2 (+https://github.com/JeffreyMing2004/NorthStar-Minecraft-Launcher)");
        http.Timeout = TimeSpan.FromMinutes(10);
    }
    public static Uri WebUri(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var legacy) && legacy.Scheme == "http" && legacy.Host is "libraries.minecraft.net" or "resources.download.minecraft.net" or "launchermeta.mojang.com" or "launcher.mojang.com") url = new UriBuilder(legacy) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidDataException("下载地址必须为不含凭据的 HTTPS 地址。");
        return uri;
    }
    public IEnumerable<Uri> Candidates(string url)
    {
        var uri = WebUri(url);
        var prefix = uri.Host switch
        {
            "piston-meta.mojang.com" or "launchermeta.mojang.com" or "piston-data.mojang.com" or "launcher.mojang.com" => "",
            "libraries.minecraft.net" or "maven.fabricmc.net" or "maven.minecraftforge.net" => "/maven",
            "resources.download.minecraft.net" => "/assets",
            "meta.fabricmc.net" => "/fabric-meta",
            _ => null
        };
        if (settings.SourceIndex != 1 && prefix is not null)
        {
            var mirror = settings.SourceIndex == 2 ? WebUri(settings.CustomSource) : new Uri("https://bmclapi2.bangbang93.com");
            yield return new Uri(mirror.AbsoluteUri.TrimEnd('/') + prefix + uri.PathAndQuery);
        }
        yield return uri;
    }
    public async Task<JsonObject> JsonAsync(string url, CancellationToken ct = default)
    {
        Exception? last = null;
        foreach (var uri in Candidates(url))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                var bytes = await MetadataAsync(response, timeout.Token);
                return JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("服务器没有返回有效 JSON 对象。");
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { last = e; }
            catch (Exception e) when (e is HttpRequestException or IOException or System.Text.Json.JsonException or InvalidDataException) { last = e; }
            await Task.Delay(250 * (attempt + 1), ct);
            }
        }
        throw new IOException("无法获取版本信息，请检查网络或下载源。", last);
    }
    public async Task<string> TextAsync(string url, CancellationToken ct = default)
    {
        Exception? last = null;
        foreach (var uri in Candidates(url))
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    return System.Text.Encoding.UTF8.GetString(await MetadataAsync(response, timeout.Token));
                }
                catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { last = e; }
                catch (Exception e) when (e is HttpRequestException or IOException) { last = e; }
                await Task.Delay(250 * (attempt + 1), ct);
            }
        throw new IOException("无法读取在线元数据，请检查网络或下载源。", last);
    }
    private static async Task<byte[]> MetadataAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const long maximum = 32 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("元数据响应过大。");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream(); var buffer = new byte[65536]; int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        { if (output.Length + count > maximum) throw new InvalidDataException("元数据响应过大。"); output.Write(buffer, 0, count); }
        return output.ToArray();
    }
    public static async Task<bool> ValidAsync(string path, string? hash, long? size = null, string algorithm = "SHA1", CancellationToken ct = default)
    {
        if (!File.Exists(path) || size is not null && new FileInfo(path).Length != size) return false;
        if (string.IsNullOrWhiteSpace(hash)) return size is not null;
        await using var file = File.OpenRead(path);
        using var digest = IncrementalHash.CreateHash(new HashAlgorithmName(algorithm));
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await file.ReadAsync(buffer, ct)) > 0) digest.AppendData(buffer, 0, read);
        return Convert.ToHexStringLower(digest.GetHashAndReset()).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }
    public async Task FileAsync(DownloadFile file, CancellationToken ct = default)
    {
        if (await ValidAsync(file.Path, file.Hash, file.Size, file.Algorithm, ct)) return;
        if (string.IsNullOrWhiteSpace(file.Url)) throw new InvalidDataException("内嵌库缺失或校验失败，请重新安装加载器。");
        Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
        var identity = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(file.Url + "\n" + file.Hash + "\n" + file.Size)))[..16];
        var partial = file.Path + "." + identity + ".part";
        var preserve = false;
        try
        {
            Exception? last = null;
            foreach (var uri in Candidates(file.Url))
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    await WaitAsync(ct);
                    try
                    {
                        var offset = File.Exists(partial) && file.Hash is not null ? new FileInfo(partial).Length : 0;
                        if (file.Size is long expected && offset >= expected) { if (File.Exists(partial)) File.Delete(partial); offset = 0; }
                        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { if (File.Exists(partial)) File.Delete(partial); throw new IOException("服务器不接受续传范围，将重新下载。"); }
                        response.EnsureSuccessStatusCode();
                        var append = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                        if (response.StatusCode == HttpStatusCode.PartialContent && (response.Content.Headers.ContentRange?.From != offset || file.Size is long total && response.Content.Headers.ContentRange?.Length != total))
                        {
                            if (File.Exists(partial)) File.Delete(partial);
                            throw new InvalidDataException("续传响应范围不一致。");
                        }
                        await using (var input = await response.Content.ReadAsStreamAsync(ct))
                        await using (var output = new FileStream(partial, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
                        {
                            var buffer = new byte[131072]; int count;
                            while (true)
                            {
                                await WaitAsync(ct);
                                count = await input.ReadAsync(buffer, ct); if (count == 0) break;
                                await output.WriteAsync(buffer.AsMemory(0, count), ct);
                                if (file.Size is long size && output.Length > size || output.Length > 32L * 1024 * 1024 * 1024) throw new InvalidDataException("下载文件超出预期大小。");
                            }
                        }
                        if (file.Hash is not null || file.Size is not null)
                            if (!await ValidAsync(partial, file.Hash, file.Size, file.Algorithm, ct)) { File.Delete(partial); throw new InvalidDataException("文件校验失败。"); }
                        await PublishAsync(partial, file.Path, ct);
                        return;
                    }
                    catch (InvalidDataException e) { if (File.Exists(partial)) File.Delete(partial); last = e; await Task.Delay(250 * (attempt + 1), ct); }
                    catch (Exception e) when (e is HttpRequestException or IOException) { last = e; await Task.Delay(250 * (attempt + 1), ct); }
                }
            }
            throw new IOException($"下载失败：{Path.GetFileName(file.Path)}", last);
        }
        catch (OperationCanceledException) { preserve = file.Hash is not null; throw; }
        finally { if (!preserve && File.Exists(partial)) File.Delete(partial); }
    }
    public async Task FilesAsync(IEnumerable<DownloadFile> files, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var jobs = files.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        long done = 0;
        await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp((int)settings.DownloadThreads, 1, 16), CancellationToken = ct }, async (file, token) =>
        {
            await FileAsync(file, token);
            progress?.Report(new("校验和下载文件", Interlocked.Increment(ref done), jobs.Length));
        });
    }
    private static async Task PublishAsync(string partial, string destination, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { File.Move(partial, destination, overwrite: true); return; }
            catch (Exception error) when (attempt < 4 && error is IOException or UnauthorizedAccessException)
            { await Task.Delay(100 * (attempt + 1), ct); }
        }
    }
    public void Dispose() => http.Dispose();
}
