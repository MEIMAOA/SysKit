using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace EduKit.Core
{
    public class UpdateInfo
    {
        public bool HasUpdate { get; set; }

        public string LatestVersion { get; set; }

        public string ReleaseUrl { get; set; }

        public string Notes { get; set; }

        public string AssetName { get; set; }

        public string AssetUrl { get; set; }

        public long AssetSize { get; set; }

        public string Sha256 { get; set; }

        public string Error { get; set; }
    }

    /// <summary>
    /// 最终版（v1.5.0）：SysKit 已终止支持，更新链接改为继任项目 ShutdownTimer-Edu。
    /// 强制更新流程：下载最新 ShutdownTimer-Edu 发布包 → 校验 SHA256 → 解压 → 启动新程序 → 退出 SysKit。
    /// </summary>
    public static class UpdateChecker
    {
        public const string SuccessorName = "ShutdownTimer-Edu";

        public const string SuccessorUrl = "https://github.com/MEIMAOA/ShutdownTimer-Edu";

        public const string ReleasesUrl = SuccessorUrl + "/releases/latest";

        private const string Repo = "MEIMAOA/ShutdownTimer-Edu";

        public static async Task<UpdateInfo> CheckAsync()
        {
            try
            {
                var release = await GitHubClient.GetLatestReleaseAsync(Repo).ConfigureAwait(false);
                if (release == null)
                {
                    return new UpdateInfo { Error = "无法连接 GitHub（可能网络受限）" };
                }

                var info = new UpdateInfo
                {
                    ReleaseUrl = string.IsNullOrEmpty(release.HtmlUrl) ? ReleasesUrl : release.HtmlUrl,
                    Notes = release.Body,
                    LatestVersion = ExtractVersion(release.TagName)
                };

                if (release.Assets != null)
                {
                    GitHubAsset best = null;
                    foreach (var asset in release.Assets)
                    {
                        var name = asset.Name ?? string.Empty;
                        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (best == null || name.IndexOf("win-x64", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            best = asset;
                            if (name.IndexOf("win-x64", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                break;
                            }
                        }
                    }

                    if (best != null)
                    {
                        info.AssetName = best.Name;
                        info.AssetUrl = best.DownloadUrl;
                        info.AssetSize = best.Size;
                        if (!string.IsNullOrEmpty(best.Digest) &&
                            best.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            info.Sha256 = best.Digest.Substring(7).ToLowerInvariant();
                        }
                    }
                }

                if (string.IsNullOrEmpty(info.Sha256) && !string.IsNullOrEmpty(release.Body))
                {
                    var match = Regex.Match(release.Body, @"SHA256[：:]\s*([0-9a-fA-F]{64})");
                    if (match.Success)
                    {
                        info.Sha256 = match.Groups[1].Value.ToLowerInvariant();
                    }
                }

                info.HasUpdate = !string.IsNullOrEmpty(info.AssetUrl);
                if (!info.HasUpdate)
                {
                    info.Error = "该版本没有找到可下载的安装包";
                }

                return info;
            }
            catch (Exception ex)
            {
                return new UpdateInfo { Error = ex.Message };
            }
        }

        private static string ExtractVersion(string tag)
        {
            if (string.IsNullOrEmpty(tag))
            {
                return string.Empty;
            }

            var match = Regex.Match(tag, @"\d+(\.\d+)+");
            return match.Success ? match.Value : tag.TrimStart('v', 'V');
        }

        /// <summary>
        /// 下载并启动 ShutdownTimer-Edu。返回 null 表示成功（调用方可退出）。
        /// </summary>
        public static async Task<string> DownloadAndLaunchSuccessorAsync(UpdateInfo info,
            Action<DownloadProgress> onProgress, CancellationToken token)
        {
            if (info == null || string.IsNullOrEmpty(info.AssetUrl))
            {
                return "没有可用的下载地址";
            }

            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                SuccessorName);
            var tempRoot = Path.Combine(Path.GetTempPath(), "SysKit-Migrate");
            var zipPath = Path.Combine(tempRoot,
                string.IsNullOrEmpty(info.AssetName) ? "ShutdownTimer-Edu.zip" : info.AssetName);
            var appDir = Path.Combine(root, "app");

            try
            {
                Directory.CreateDirectory(tempRoot);
                await GitHubClient.DownloadFileAsync(info.AssetUrl, zipPath, onProgress, token)
                    .ConfigureAwait(false);

                if (!string.IsNullOrEmpty(info.Sha256))
                {
                    var hash = GitHubClient.GetSha256(zipPath);
                    if (!string.Equals(hash, info.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return "更新包校验失败（SHA256 不匹配）";
                    }
                }

                if (Directory.Exists(appDir))
                {
                    Directory.Delete(appDir, true);
                }

                Directory.CreateDirectory(appDir);
                ZipFile.ExtractToDirectory(zipPath, appDir);

                var exes = Directory.GetFiles(appDir, "*.exe", SearchOption.AllDirectories)
                    .Where(f =>
                    {
                        var n = Path.GetFileName(f).ToLowerInvariant();
                        return !n.StartsWith("unins") && n.IndexOf("update", StringComparison.Ordinal) < 0 &&
                               n.IndexOf("vcredist", StringComparison.Ordinal) < 0;
                    })
                    .ToList();

                if (exes.Count == 0)
                {
                    return "更新包中没有找到可执行文件";
                }

                var main = exes.FirstOrDefault(f =>
                               Path.GetFileName(f).IndexOf(SuccessorName, StringComparison.OrdinalIgnoreCase) >= 0)
                           ?? exes.FirstOrDefault(f =>
                               Path.GetFileName(f).IndexOf("ShutdownTimer", StringComparison.OrdinalIgnoreCase) >= 0)
                           ?? exes[0];

                Process.Start(new ProcessStartInfo
                {
                    FileName = main,
                    WorkingDirectory = Path.GetDirectoryName(main),
                    UseShellExecute = true
                });

                try
                {
                    File.Delete(zipPath);
                }
                catch
                {
                    // 清理失败忽略
                }

                return null;
            }
            catch (OperationCanceledException)
            {
                return "已取消更新";
            }
            catch (Exception ex)
            {
                return "更新失败：" + ex.Message;
            }
        }
    }
}
