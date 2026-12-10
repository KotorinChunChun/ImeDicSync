using System.Windows;

namespace ImeSync;

internal partial class MainWindow
{
    private GoogleToolState? googleTool;

    /// <summary>Shows the Google Japanese Input version in the details popup when it is not the tested one.</summary>
    private async Task LoadGoogleVersionAsync()
    {
        try
        {
            googleTool = await service.GetGoogleToolStateAsync();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            googleTool = null;
        }
        bool show = googleTool is { Found: true, Tested: false };
        GoogleVersionPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        GoogleVersionText.Text = googleTool?.Summary ?? "";
        GoogleVersionText.SetResourceReference(ForegroundProperty, googleTool?.WriteAllowed == true ? "Muted" : "Issue");
        ApproveGoogleVersionButton.Visibility = googleTool is { Found: true, WriteAllowed: false }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ApproveGoogleVersion_Click(object sender, RoutedEventArgs e)
    {
        if (googleTool is not { Found: true, WriteAllowed: false, Version: { } version })
        {
            return;
        }
        StatusDetails.IsOpen = false;
        if (!await ShowConfirmationAsync("Google日本語入力の版を許可",
                $"Google日本語入力 {version} での辞書の書き込みと再読み込みは、まだ確認していません。" +
                "許可すると、この版に限ってGoogle辞書への書き込みを再開します。書き込みの前にはこれまでどおり辞書を退避します。" +
                "Google日本語入力が更新されると、再び書き込みを止めます。",
                "この版で許可する"))
        {
            return;
        }
        try
        {
            googleTool = await service.ApproveGoogleVersionAsync(version);
            SetStatus(googleTool.Summary);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetStatus($"Google日本語入力の版を許可できませんでした。{error.Message}");
        }
    }
}
