using System;
using System.Windows;
using System.Windows.Controls;
using EduKit.Core;

namespace EduKit.Views
{
    public partial class SettingsPage : UserControl
    {
        public SettingsPage()
        {
            InitializeComponent();
            Loaded += (s, e) => LoadValues();
        }

        private void LoadValues()
        {
            DarkSwitch.IsChecked = ThemeManager.IsDark;
            AutoStartSwitch.IsChecked = AppData.IsAutoStartEnabled();
            VersionText.Text = "v" + App.Version + " · " + (Environment.Is64BitProcess ? "64 位" : "32 位") +
                               " · 已终止支持";
            DataPathText.Text = "数据目录：" + AppData.Dir;
            UpdateText.Text = "更新地址已迁移至 " + UpdateChecker.SuccessorUrl;
        }

        private void Dark_Click(object sender, RoutedEventArgs e)
        {
            var dark = DarkSwitch.IsChecked == true;
            AppData.Settings.DarkMode = dark;
            ThemeManager.Apply(dark);
            AppData.SaveSettings();
            App.Shell?.SyncThemeIcon();
        }

        private void AutoStart_Click(object sender, RoutedEventArgs e)
        {
            var enabled = AutoStartSwitch.IsChecked == true;
            AppData.Settings.StartWithWindows = enabled;
            AppData.TryApplyAutoStart(enabled);
            AppData.SaveSettings();
        }

        private void OpenData_Click(object sender, RoutedEventArgs e)
        {
            Native.OpenDataFolder();
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            if (!Ui.Confirm("确定恢复默认设置吗？（不会删除图吧工具箱路径）"))
            {
                return;
            }

            AppData.ResetSettings();
            App.Shell?.SyncThemeIcon();
            LoadValues();
            Ui.Info("已恢复默认设置。");
        }

        private void Github_Click(object sender, RoutedEventArgs e)
        {
            Native.OpenUrl(App.ProjectUrl);
        }

        private void GithubReleases_Click(object sender, RoutedEventArgs e)
        {
            Native.OpenUrl(UpdateChecker.ReleasesUrl);
        }

        private void Migrate_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new EolWindow { Owner = Window.GetWindow(this) };
            dialog.ShowDialog();
            Application.Current.Shutdown();
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }
    }
}
