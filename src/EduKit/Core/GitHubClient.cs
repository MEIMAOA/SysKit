using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EduKit.Core
{
    public class DownloadProgress
    {
        public long Received { get; set; }

        public long Total { get; set; }

        public double BytesPerSecond { get; set; }

        public double Percent => Total > 0 ? Received * 100.0 / Total : 0;

        public string SpeedText => Native.FormatBytes(BytesPerSecond) + "/s";

        public string SizeText => Total > 0
            ? Native.FormatBytes(Received) + " / " + Native.FormatBytes(Total)
            : Native.FormatBytes(Received);

        public string EtaText
        {
            get
            {
                if (Total <= 0 || BytesPerSecond <= 0 || Received >= Total)
                {
                    return string.Empty;
                }

                var seconds = (long)((Total - Received) / BytesPerSecond);
                return seconds >= 60 ? (seconds / 60) + " 分 " + (seconds % 60) + " 秒" : seconds + " 秒";
            }
        }
    }

    [DataContract]
    public class GitHubRelease
    {
        [DataMember(Name = "tag_name")] public string TagName { get; set; }

        [DataMember(Name = "name")] public string Name { get; set; }

        [DataMember(Name = "body")] public string Body { get; set; }

        [DataMember(Name = "html_url")] public string HtmlUrl { get; set; }

        [DataMember(Name = "prerelease")] public bool Prerelease { get; set; }

        [DataMember(Name = "assets")] public List<GitHubAsset> Assets { get; set; }
    }

    [DataContract]
    public class GitHubAsset
    {
        [DataMember(Name = "name")] public string Name { get; set; }

        [DataMember(Name = "size")] public long Size { get; set; }

        [DataMember(Name = "browser_download_url")] public string DownloadUrl { get; set; }

        [DataMember(Name = "digest")] public string Digest { get; set; }
    }

    /// <summary>GitHub Releases API 的极简客户端（下载、查询最新版本）。</summary>
    public static class GitHubClient
    {
        /// <summary>分片大小：256 KB。经验上 GitHub 资源 CDN 对超大单请求容易挂起，小分片更可靠。</summary>
        private const int ChunkSize = 262144;

        /// <summary>并行分片连接数（多连接可显著提升慢速/受限网络下的下载速度）。</summary>
        private const int WorkerCount = 32;

        private const int MaxAttempts = 4;

        private static readonly HttpClient Client = CreateClient(true);

        private static readonly HttpClient NoRedirectClient = CreateClient(false);

        private static HttpClient CreateClient(bool allowRedirect)
        {
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = allowRedirect })
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("EduKit/" + App.Version);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        public static async Task<GitHubRelease> GetLatestReleaseAsync(string repo)
        {
            try
            {
                var json = await Client.GetStringAsync("https://api.github.com/repos/" + repo + "/releases/latest")
                    .ConfigureAwait(false);
                using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)))
                {
                    return (GitHubRelease)new DataContractJsonSerializer(typeof(GitHubRelease)).ReadObject(stream);
                }
            }
            catch
            {
                return null;
            }
        }

        private sealed class DownloadState
        {
            public string Location;
        }

        /// <summary>
        /// 下载文件，按块回调进度（约每 200ms 一次），支持取消。
        /// 实现要点：先解析重定向，再用 Range 分片并行下载（避免大文件整包 GET 在部分网络下卡在“准备下载”），
        /// 支持断点续传式重试；若服务器不支持 Range 则退回普通流式下载。
        /// </summary>
        public static async Task DownloadFileAsync(string url, string destination,
            Action<DownloadProgress> onProgress, CancellationToken token, long knownTotal = 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");

            var location = await ResolveLocationAsync(url, token).ConfigureAwait(false);

            // 探测是否支持 Range 分片
            long total = 0;
            var rangeSupported = false;
            using (var probe = await SendRangeAsync(location, 0, 0, token).ConfigureAwait(false))
            {
                if (probe.StatusCode == HttpStatusCode.PartialContent)
                {
                    var cr = probe.Content.Headers.ContentRange;
                    if (cr != null && cr.Length.HasValue && cr.Length.Value > 0)
                    {
                        total = cr.Length.Value;
                        rangeSupported = true;
                    }
                }
                else if (probe.StatusCode == HttpStatusCode.OK)
                {
                    rangeSupported = false;
                }
            }

            if (rangeSupported && total > 0)
            {
                await DownloadParallelAsync(url, location, total, destination, onProgress, token)
                    .ConfigureAwait(false);
                return;
            }

            // 服务器不支持 Range（或未知总大小）：退回普通流式下载
            await DownloadStreamAsync(url, location, knownTotal, destination, onProgress, token)
                .ConfigureAwait(false);
        }

        /// <summary>解析 GitHub 资源地址的 302 跳转，得到最终 CDN 地址；若本来就是直链则原样返回。</summary>
        private static async Task<string> ResolveLocationAsync(string url, CancellationToken token)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        req.Headers.Range = new RangeHeaderValue(0, 0);
                        using (var resp = await NoRedirectClient
                                   .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                                   .ConfigureAwait(false))
                        {
                            if ((int)resp.StatusCode >= 300 && (int)resp.StatusCode < 400 &&
                                resp.Headers.Location != null)
                            {
                                var loc = resp.Headers.Location;
                                if (!loc.IsAbsoluteUri)
                                {
                                    loc = new Uri(new Uri(url), loc);
                                }

                                return loc.ToString();
                            }

                            return url;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested)
                    {
                        throw;
                    }

                    throw new TimeoutException("连接下载服务器超时");
                }
            }
        }

        private static async Task<HttpResponseMessage> SendRangeAsync(string location, long start, long end,
            CancellationToken token)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, location);
            req.Headers.Range = new RangeHeaderValue(start, end);
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(90));
                try
                {
                    return await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested)
                    {
                        throw;
                    }

                    throw new TimeoutException("连接下载服务器超时");
                }
            }
        }

        private static async Task<int> ReadWithTimeoutAsync(Stream stream, byte[] buffer, int offset, int count,
            CancellationToken token, int timeoutMs)
        {
            var readTask = stream.ReadAsync(buffer, offset, count, token);
            var done = await Task.WhenAny(readTask, Task.Delay(timeoutMs, token)).ConfigureAwait(false);
            if (done != readTask)
            {
                token.ThrowIfCancellationRequested();
                var ignoredTask = readTask.ContinueWith(t =>
                {
                    var ignored = t.Exception;
                }, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException("下载数据读取超时");
            }

            return await readTask.ConfigureAwait(false);
        }

        private static async Task DownloadParallelAsync(string originalUrl, string initialLocation, long total,
            string destination, Action<DownloadProgress> onProgress, CancellationToken token)
        {
            var chunkCount = (int)((total + ChunkSize - 1) / ChunkSize);
            var workers = Math.Min(WorkerCount, chunkCount);
            var state = new DownloadState { Location = initialLocation };
            var sw = Stopwatch.StartNew();
            long received = 0;
            var lastReport = TimeSpan.Zero;
            var statsLock = new object();
            var writeLock = new object();
            var errorLock = new object();
            Exception firstError = null;
            var nextChunk = -1;

            FileStream fs = null;
            var failCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                fs = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 81920, true);
                fs.SetLength(total);

                var fsRef = fs;
                Action report = () =>
                {
                    lock (statsLock)
                    {
                        var now = sw.Elapsed;
                        if (received < total && now - lastReport < TimeSpan.FromMilliseconds(200))
                        {
                            return;
                        }

                        lastReport = now;
                        onProgress?.Invoke(new DownloadProgress
                        {
                            Received = received,
                            Total = total,
                            BytesPerSecond = now.TotalSeconds > 0 ? received / now.TotalSeconds : 0
                        });
                    }
                };

                report();

                var tasks = new Task[workers];
                for (var w = 0; w < workers; w++)
                {
                    tasks[w] = Task.Run(async () =>
                    {
                        var buffer = new byte[65536];
                        while (true)
                        {
                            if (failCts.IsCancellationRequested)
                            {
                                return;
                            }

                            var idx = Interlocked.Increment(ref nextChunk);
                            if (idx >= chunkCount)
                            {
                                return;
                            }

                            var start = (long)idx * ChunkSize;
                            var end = Math.Min(start + ChunkSize - 1, total - 1);
                            var expected = (int)(end - start + 1);
                            Exception last = null;
                            var done = false;

                            for (var attempt = 1; attempt <= MaxAttempts && !done; attempt++)
                            {
                                if (failCts.IsCancellationRequested)
                                {
                                    return;
                                }

                                try
                                {
                                    var loc = state.Location;
                                    using (var resp = await SendRangeAsync(loc, start, end, failCts.Token)
                                               .ConfigureAwait(false))
                                    {
                                        if (resp.StatusCode == HttpStatusCode.Forbidden ||
                                            resp.StatusCode == HttpStatusCode.Unauthorized)
                                        {
                                            // 签名链接过期：刷新后重试
                                            state.Location =
                                                await ResolveLocationAsync(originalUrl, failCts.Token)
                                                    .ConfigureAwait(false);
                                            throw new IOException("下载链接已过期，正在刷新…");
                                        }

                                        if (resp.StatusCode != HttpStatusCode.PartialContent)
                                        {
                                            throw new IOException("服务器未返回分片（HTTP " +
                                                                  (int)resp.StatusCode + "）");
                                        }

                                        var cr = resp.Content.Headers.ContentRange;
                                        if (cr != null && cr.From.HasValue && cr.From.Value != start)
                                        {
                                            throw new IOException("分片位置不匹配");
                                        }

                                        using (var s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                        {
                                            var got = 0;
                                            while (got < expected)
                                            {
                                                var read = await ReadWithTimeoutAsync(s, buffer, 0,
                                                    Math.Min(buffer.Length, expected - got), failCts.Token,
                                                    60000).ConfigureAwait(false);
                                                if (read <= 0)
                                                {
                                                    break;
                                                }

                                                lock (writeLock)
                                                {
                                                    fsRef.Seek(start + got, SeekOrigin.Begin);
                                                    fsRef.Write(buffer, 0, read);
                                                }

                                                got += read;
                                            }

                                            if (got < expected)
                                            {
                                                throw new IOException("分片读取不完整");
                                            }
                                        }
                                    }

                                    done = true;
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    last = ex;
                                    if (attempt < MaxAttempts)
                                    {
                                        try
                                        {
                                            await Task.Delay(300 * attempt, failCts.Token).ConfigureAwait(false);
                                        }
                                        catch
                                        {
                                            // ignored
                                        }
                                    }
                                }
                            }

                            if (!done)
                            {
                                lock (errorLock)
                                {
                                    if (firstError == null)
                                    {
                                        firstError = new IOException("下载中断：" +
                                                                     (last != null ? last.Message : "未知错误"));
                                    }
                                }

                                failCts.Cancel();
                                return;
                            }

                            lock (statsLock)
                            {
                                received += expected;
                            }

                            report();
                        }
                    });
                }

                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 在下方统一判断
                }

                if (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }

                if (firstError != null)
                {
                    try
                    {
                        fs.Dispose();
                        fs = null;
                    }
                    catch
                    {
                        // ignored
                    }

                    try
                    {
                        if (File.Exists(destination))
                        {
                            File.Delete(destination);
                        }
                    }
                    catch
                    {
                        // ignored
                    }

                    throw firstError;
                }

                lock (statsLock)
                {
                    received = total;
                    lastReport = TimeSpan.Zero;
                }

                report();
            }
            finally
            {
                try
                {
                    fs?.Dispose();
                }
                catch
                {
                    // ignored
                }

                failCts.Dispose();
            }
        }

        private static async Task DownloadStreamAsync(string originalUrl, string location, long knownTotal,
            string destination, Action<DownloadProgress> onProgress, CancellationToken token)
        {
            HttpResponseMessage response;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    response = await Client.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested)
                    {
                        throw;
                    }

                    throw new TimeoutException("连接下载服务器超时");
                }
            }

            using (response)
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? knownTotal;
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.ReadWrite,
                           81920, true))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    var stopwatch = Stopwatch.StartNew();
                    var lastReport = TimeSpan.Zero;

                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var read = await ReadWithTimeoutAsync(input, buffer, 0, buffer.Length, token, 60000)
                            .ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        output.Write(buffer, 0, read);
                        received += read;

                        if (stopwatch.Elapsed - lastReport > TimeSpan.FromMilliseconds(200) ||
                            (total > 0 && received >= total))
                        {
                            lastReport = stopwatch.Elapsed;
                            onProgress?.Invoke(new DownloadProgress
                            {
                                Received = received,
                                Total = total,
                                BytesPerSecond = stopwatch.Elapsed.TotalSeconds > 0
                                    ? received / stopwatch.Elapsed.TotalSeconds
                                    : 0
                            });
                        }
                    }

                    onProgress?.Invoke(new DownloadProgress
                    {
                        Received = received,
                        Total = total > 0 ? total : received,
                        BytesPerSecond = stopwatch.Elapsed.TotalSeconds > 0
                            ? received / stopwatch.Elapsed.TotalSeconds
                            : 0
                    });
                }
            }
        }

        public static string GetSha256(string file)
        {
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var stream = File.OpenRead(file))
                {
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
