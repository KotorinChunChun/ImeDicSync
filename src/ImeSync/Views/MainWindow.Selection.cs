using System.Windows.Interop;

namespace ImeSync;

internal partial class MainWindow
{
    private bool registeringSelection;
    internal event Action<string, bool>? RegistrationNotice;

    /// <summary>Registers the words selected in the foreground application.</summary>
    internal async Task RegisterSelectionAsync()
    {
        if (closed || registeringSelection) return;
        registeringSelection = true;
        try
        {
            var text = await SelectionReader.ReadAsync(new WindowInteropHelper(this).Handle);
            var selected = SelectionWords.Parse(text ?? "");
            if (selected.Words.Count == 0)
            {
                Notice("選択中の文字を取得できませんでした。", true);
                return;
            }
            if (selected.Words.Count > SelectionWords.Limit)
            {
                Notice($"一度に登録できるのは{SelectionWords.Limit:N0}語までです。選択範囲を減らしてください。", true);
                return;
            }
            for (int waited = 0; !CanSyncFromTray && waited < 50 && !closed; waited++) await Task.Delay(200);
            if (!CanSyncFromTray)
            {
                Notice("処理が終わってから、もう一度お試しください。", true);
                return;
            }
            await RunActionAsync("選択した単語を登録しています…", async () =>
            {
                try { return await RegisterSelectionAsync(selected); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Notice(error.Message, true);
                    throw;
                }
            });
        }
        catch (Exception error) when (error is not OutOfMemoryException) { Notice(error.Message, true); }
        finally { registeringSelection = false; }
    }

    private async Task<string?> RegisterSelectionAsync(SelectedWordSet selected)
    {
        var snapshot = await service.RefreshAsync();
        var targets = snapshot.Dictionaries.Where(item => item.ExcludedEntryCount == 0).ToArray();
        var last = userPreferences.LastRegistrationDictionary;
        var target = targets.FirstOrDefault(item => item.Id == last) ?? (targets.Length == 1 ? targets[0] : null);
        var remaining = selected.Words;
        IReadOnlyList<DictionaryWord> registered = [];
        int known = 0, skipped = selected.Skipped;
        if (target is not null && selected.Words.Count <= SelectionWords.ImmediateLimit)
        {
            var plan = SelectionWords.Plan(selected, target, JapaneseReading.Estimate);
            (remaining, known, skipped) = (plan.NeedsReading, plan.AlreadyRegistered, plan.Skipped);
            if (plan.Ready.Count > 0)
            {
                var next = await service.EditWordsAsync(target.Id, target.Identity, Additions(plan.Ready));
                registered = plan.Ready;
                await FinishSelectionAsync(next, target, registered);
                snapshot = next;
            }
            Notice(Describe(registered, target.Name, known, skipped, remaining.Count), registered.Count == 0);
        }
        if (remaining.Count > 0)
        {
            var dialog = new WordBatchWindow(service, snapshot.Dictionaries, target?.Id ?? last, remaining, JapaneseReading.Estimate);
            if (IsVisible) dialog.Owner = this;
            if (ShowDictionaryDialog(dialog) == true && dialog is { Result: { } next, Target: { } chosen })
            {
                // One undo returns everything that came from this selection.
                await FinishSelectionAsync(next, chosen, chosen.Id == target?.Id ? [.. registered, .. dialog.Registered] : dialog.Registered);
                Notice(Describe(dialog.Registered, chosen.Name, 0, 0, 0), false);
                registered = [.. registered, .. dialog.Registered];
            }
        }
        return registered.Count == 0 ? null : $"選択した単語を{registered.Count:N0}語登録しました";
    }

    private async Task FinishSelectionAsync(LocalDictionaryState next, ImeDictionary dictionary, IReadOnlyList<DictionaryWord> words)
    {
        await RenderStateAsync(next);
        RememberWordEdit(dictionary, Additions(words));
        UpdateActions();
        await RememberRegistrationAsync(dictionary.Id);
    }

    private static WordChange[] Additions(IReadOnlyList<DictionaryWord> words) =>
        words.Select(word => new WordChange(null, word)).ToArray();

    private static string Describe(IReadOnlyList<DictionaryWord> words, string dictionary, int known, int skipped, int pending)
    {
        var parts = new List<string>();
        if (words.Count > 0)
            parts.Add(string.Join("、", words.Take(4).Select(word => $"{Shorten(word.Surface)}（{Shorten(word.Reading)}）")) +
                (words.Count > 4 ? $" ほか{words.Count - 4:N0}語" : "") + $"を「{Shorten(dictionary)}」に登録しました。");
        if (known > 0) parts.Add($"{known:N0}語は登録済みです。");
        if (skipped > 0) parts.Add($"{skipped:N0}語は長さまたは文字の制限により対象外です。");
        if (pending > 0) parts.Add($"{pending:N0}語はよみを入力してください。");
        return string.Join("", parts);

        static string Shorten(string value) => value.Length > 20 ? value[..19] + "…" : value;
    }

    private void Notice(string text, bool warning) => RegistrationNotice?.Invoke(text, warning);
}
