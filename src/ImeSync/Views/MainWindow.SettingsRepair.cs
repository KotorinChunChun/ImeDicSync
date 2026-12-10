using System.Windows;

namespace ImeSync;

internal partial class MainWindow
{
    private async void SettingsRepair_Click(object sender, RoutedEventArgs e) =>
        await RunActionAsync("同期設定の修復を開いています…", async () =>
        {
            var window = new SettingsRepairWindow(service) { Owner = this };
            // Keep this instance's automatic sync paused until the user finishes the repair.
            window.ShowDialog();
            if (!window.Changed)
                return null;
            await RenderStateAsync(await service.RefreshAsync());
            return "同期設定を読み直しました";
        });
}
