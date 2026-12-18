using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using EduKit.Core;

namespace EduKit.Views
{
    /// <summary>
    /// 最终版强制更新窗口：提示 SysKit 已终止支持，强制用户迁移到 ShutdownTimer-Edu。
    /// 无法通过关闭按钮 / Esc / Alt+F4 跳过；只能「立即更新」或「退出程序」。
    /// </summary>
    public partial class EolWindow : Window
    {
        private UpdateInfo _info;
        private CancellationTokenSource _cts;
        private bool _busy;
        private bool _allowClose;

        public EolWindow()
        {
            InitializeComponent();
            Loaded += async (s, e) => await LoadLatestAsync();
        }

        private async Task LoadLatestAsync()
        {
            LatestText.Text = "正在获取 ShutdownTimer-Edu 最新版本…";
            try
            {
                _info = await UpdateChecker.CheckAsync();
            }
            catch (Exception ex)
            {
                _info = new UpdateInfo { Error = ex.Message };
            }

            if (_info == null || !string.IsNullOrEmpty(_info.Error) || string.IsNullOrEmpty(_info.AssetUrl))
            {
                LatestText.Text = "无法获取最新版本信息：" + (_info?.Error ?? "未知错误") +
                                  "。可点击「打开发布页」手动下载 ShutdownTimer-Edu。";
                MigrateButton.Content = "重试并更新";
                return;
            }

            LatestText.Text = "最新版本：ShutdownTimer-Edu v" + _info.LatestVersion + "（" +
                              Native.FormatBytes(_info.AssetSize) + "）";
            MigrateButton.Content = "立即更新到 ShutdownTimer-Edu";
        }

        private async void Migrate_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }

            if (_info == null || !string.IsNullOrEmpty(_info.Error) || string.IsNullOrEmpty(_info.AssetUrl))
            {
                await LoadLatestAsync();
                if (_info == null || string.IsNullOrEmpty(_info.AssetUrl))
                {
                    return;
                }
            }

            _busy = true;
            _cts = new CancellationTokenSource();
            MigrateButton.IsEnabled = false;
            OpenButton.IsEnabled = false;
            ExitButton.IsEnabled = false;
            CancelButton.Visibility = Visibility.Visible;
            Progress.Visibility = Visibility.Visible;
            Progress.Value = 0;
            StatusText.Text = "正在连接下载服务器…";

            try
            {
                var error = await UpdateChecker.DownloadAndLaunchSuccessorAsync(_info, progress =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Progress.Value = progress.Percent;
                        StatusText.Text = "正在下载 ShutdownTimer-Edu：" + progress.SizeText + " · " +
                                          progress.SpeedText +
                                          (string.IsNullOrEmpty(progress.EtaText)
                                              ? ""
                                              : " · 剩余 " + progress.EtaText) +
                                          "（" + progress.Percent.ToString("0") + "%）";
                    }));
                }, _cts.Token, status =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        StatusText.Text = status;
                        if (status.StartsWith("正在启动", StringComparison.Ordinal))
                        {
                            // 启动新程序时临时取消置顶，避免遮挡可能出现的 UAC / 安全提示
                            Topmost = false;
                        }
                    }));
                });

                if (error == null)
                {
                    StatusText.Text = "已启动 ShutdownTimer-Edu，SysKit 即将退出…";
                    Progress.Value = 100;
                    _allowClose = true;
                    await Task.Delay(900);
                    DialogResult = true;
                    Close();
                    return;
                }

                StatusText.Text = error;
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "已取消更新。";
            }
            catch (Exception ex)
            {
                StatusText.Text = "更新失败：" + ex.Message;
            }
            finally
            {
                _busy = false;
                _cts?.Dispose();
                _cts = null;
                CancelButton.Visibility = Visibility.Collapsed;
                if (!_allowClose)
                {
                    Topmost = true;
                    MigrateButton.IsEnabled = true;
                    OpenButton.IsEnabled = true;
                    ExitButton.IsEnabled = true;
                }
            }
        }

        private void CancelDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                StatusText.Text = "正在取消下载…";
                _cts?.Cancel();
            }
        }

        /// <summary>仅用于 --render 截图后关闭窗口。</summary>
        public void CloseForScreenshot()
        {
            _allowClose = true;
            Close();
        }

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            Native.OpenUrl(string.IsNullOrEmpty(_info?.ReleaseUrl) ? UpdateChecker.ReleasesUrl : _info.ReleaseUrl);
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            _allowClose = true;
            DialogResult = false;
            Close();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
            }
        }
    }
}
