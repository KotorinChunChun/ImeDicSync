using System.Windows;

namespace ImeSync;

internal partial class CloudWindow
{
    private CloudEncryptionStatus? encryption;
    private string? encryptionConnection;
    private bool encryptionLoading;
    private int encryptionVersion;

    /// <summary>Reloads the encryption state when the active connection changed.</summary>
    private void RenderEncryption(bool force = false)
    {
        string? active = state.Active?.Id;
        EncryptionPanel.Visibility = active is null ? Visibility.Collapsed : Visibility.Visible;
        if (active is null)
        {
            encryption = null;
            encryptionConnection = null;
            ClearPassphrases();
            return;
        }
        if (force || active != encryptionConnection)
        {
            encryptionConnection = active;
            _ = LoadEncryptionAsync();
        }
    }

    private async Task LoadEncryptionAsync(Func<Task<CloudEncryptionStatus>>? operation = null)
    {
        int version = ++encryptionVersion;
        encryptionLoading = true;
        encryption = null;
        EncryptionStatusText.Text = "暗号化の状態を確認しています…";
        UpdateEncryptionActions();
        try
        {
            var result = await (operation ?? service.GetCloudEncryptionAsync)();
            if (!closed && version == encryptionVersion)
            {
                encryption = result;
                EncryptionStatusText.Text = result.Summary;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!closed && version == encryptionVersion)
            {
                EncryptionStatusText.Text = $"暗号化の状態を確認できませんでした。{error.Message}";
            }
        }
        finally
        {
            if (!closed && version == encryptionVersion)
            {
                encryptionLoading = false;
                UpdateEncryptionActions();
            }
        }
    }

    private async void Encryption_Click(object sender, RoutedEventArgs e)
    {
        if (busy || encryptionLoading)
        {
            return;
        }
        if (encryption is null)
        {
            await LoadEncryptionAsync();
            return;
        }

        string passphrase = PassphraseInput.Password;
        if (encryption.CanEnable)
        {
            if (passphrase != PassphraseConfirmInput.Password)
            {
                EncryptionStatusText.Text = "確認用のパスフレーズが一致しません。";
                return;
            }
            if (!await ConfirmAsync("同期データを暗号化しますか？",
                    "この接続先の辞書データを、パスフレーズから作った鍵で暗号化します。ほかのPCで同期するときも同じパスフレーズを入力します。" +
                    "パスフレーズを忘れると、同期先のデータは復元できません。同期名のハッシュ、ファイルの数・サイズ・更新時刻は暗号化されません。",
                    "暗号化する"))
            {
                return;
            }
        }
        ClearPassphrases();
        busy = true;
        UpdateActions();
        try
        {
            await LoadEncryptionAsync(encryption.CanEnable
                ? () => service.EnableCloudEncryptionAsync(passphrase)
                : () => service.UnlockCloudEncryptionAsync(passphrase));
            StatusText.Text = encryption?.Encrypted == true && encryption.Unlocked ? "暗号化の鍵をこのPCに保存しました" : StatusText.Text;
        }
        finally
        {
            busy = false;
            UpdateActions();
        }
    }

    private void Passphrase_Changed(object sender, RoutedEventArgs e) => UpdateEncryptionActions();

    private void UpdateEncryptionActions()
    {
        bool enable = encryption?.CanEnable == true;
        bool unlock = encryption is { Encrypted: true, Unlocked: false };
        EncryptionInputs.Visibility = enable || unlock ? Visibility.Visible : Visibility.Collapsed;
        PassphraseConfirmFields.Visibility = enable ? Visibility.Visible : Visibility.Hidden;
        EncryptionButton.Visibility = enable || unlock || (encryption is null && !encryptionLoading)
            ? Visibility.Visible : Visibility.Collapsed;
        EncryptionButton.Content = enable ? "暗号化を有効にする" : unlock ? "パスフレーズを入力" : "再確認";
        EncryptionButton.IsEnabled = !busy && !encryptionLoading && (encryption is null ||
            PassphraseInput.Password.Length >= (enable ? CloudSyncService.MinimumPassphraseLength : 1) &&
            (!enable || PassphraseConfirmInput.Password.Length > 0));
    }

    private void ClearPassphrases()
    {
        PassphraseInput.Clear();
        PassphraseConfirmInput.Clear();
    }
}
