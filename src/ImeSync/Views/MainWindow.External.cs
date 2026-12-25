using System.Windows;

namespace ImeSync;

internal partial class MainWindow
{
    private async void ExternalImes_Click(object sender, RoutedEventArgs e) => await OpenExternalImesAsync();

    private Task OpenExternalImesAsync() => RunActionAsync("接続を確認しています…", async () =>
    {
        var window = new ExternalImeWindow(service, state.Dictionaries) { Owner = this };
        ShowDictionaryDialog(window);
        if (window.Changed) await RenderStateAsync(await service.RefreshAsync());
        return null;
    });
}
