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

        /// <summary>删除文件上的 Zone.Identifier 备用数据流（解除“来自 Internet”标记），失败忽略。</summary>
        private static void UnblockFile(string path)
        {
            try
            {
                File.Delete(path + ":Zone.Identifier");
            }
            catch
            {
                // 文件没有该数据流或不受支持时忽略
            }
        }

        /// <summary>迁移安装根目录：优先 %LOCALAPPDATA%\ShutdownTimer-Edu，不可写时回退到 %APPDATA% 或程序目录。</summary>
        private static string ResolveInstallRoot()
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SuccessorName),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SuccessorName),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, SuccessorName)
            };

            foreach (var candidate in candidates)
            {
                try
                {
                    Directory.CreateDirectory(candidate);
                    var probe = Path.Combine(candidate, ".write-test");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                    return candidate;
                }
                catch
                {
                    // 尝试下一个候选目录
                }
            }

            return candidates[0];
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
            Action<DownloadProgress> onProgress, CancellationToken token, Action<string> onStatus = null)
        {
            if (info == null || string.IsNullOrEmpty(info.AssetUrl))
            {
                return "没有可用的下载地址";
            }

            var root = ResolveInstallRoot();
            var tempRoot = Path.Combine(root, "download");
            var zipPath = Path.Combine(tempRoot,
                string.IsNullOrEmpty(info.AssetName) ? "ShutdownTimer-Edu.zip" : info.AssetName);
            var appDir = Path.Combine(root, "app");

            try
            {
                Directory.CreateDirectory(tempRoot);
                onStatus?.Invoke("正在连接下载服务器…");
                await GitHubClient.DownloadFileAsync(info.AssetUrl, zipPath, onProgress, token, info.AssetSize)
                    .ConfigureAwait(false);

                if (!string.IsNullOrEmpty(info.Sha256))
                {
                    onStatus?.Invoke("下载完成，正在校验 SHA256…");
                    var hash = GitHubClient.GetSha256(zipPath);
                    if (!string.Equals(hash, info.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return "更新包校验失败（SHA256 不匹配）";
                    }
                }

                onStatus?.Invoke("校验通过，正在解压安装…");
                if (Directory.Exists(appDir))
                {
                    Directory.Delete(appDir, true);
                }

                Directory.CreateDirectory(appDir);
                UnblockFile(zipPath);
                ZipFile.ExtractToDirectory(zipPath, appDir);
                onStatus?.Invoke("正在启动 ShutdownTimer-Edu…");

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

                // 清除下载标记（Zone.Identifier），避免 ShellExecute 弹出「打开文件 - 安全警告」
                foreach (var exe in exes)
                {
                    UnblockFile(exe);
                }

                try
                {
                    // 优先用 CreateProcess 直接启动，绕过 ShellExecute 的安全警告（该对话框可能被强制更新窗口遮挡）
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = main,
                        WorkingDirectory = Path.GetDirectoryName(main),
                        UseShellExecute = false
                    });
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // 目标需要管理员权限（UAC）等场景回退到 ShellExecute
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = main,
                        WorkingDirectory = Path.GetDirectoryName(main),
                        UseShellExecute = true
                    });
                }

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
                try
                {
                    if (File.Exists(zipPath))
                    {
                        File.Delete(zipPath);
                    }
                }
                catch
                {
                    // ignored
                }

                return "已取消更新";
            }
            catch (Exception ex)
            {
                return "更新失败：" + ex.Message;
            }
        }
    }
}
