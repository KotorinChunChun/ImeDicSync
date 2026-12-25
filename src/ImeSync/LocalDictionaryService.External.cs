namespace ImeSync;

/// <summary>One of the other IMEs as shown to the user.</summary>
internal sealed record ExternalImeView(ExternalImeKind Kind, string Name, ExternalImeStatus Status, bool WritesDirectly, ExternalImeLink? Link);
internal sealed record ExternalImePreview(int ToIme, int ToDictionary, int Unsupported, string Fingerprint);

internal sealed partial class LocalDictionaryService
{
    private readonly ExternalImeStore externalStore;
    private readonly IReadOnlyList<IExternalIme> externalImes;

    public AtokWordFiles? AtokFiles => externalImes.OfType<AtokWordFiles>().FirstOrDefault();

    public Task<IReadOnlyList<ExternalImeView>> GetExternalImesAsync() => Run<IReadOnlyList<ExternalImeView>>(() =>
    {
        var links = externalStore.Read();
        return externalImes.Select(ime => new ExternalImeView(ime.Kind, ime.Name, ime.GetStatus(), ime.WritesDirectly,
            links.FirstOrDefault(link => link.Ime == ime.Kind))).ToArray();
    });

    public Task<ExternalImePreview> PreviewExternalImeAsync(ExternalImeKind kind, DictionaryId dictionary, string? target) => Run(() =>
        PreviewExternal(ExternalIme(kind), NewExternalLink(kind, dictionary, target)));

    /// <summary>Connects the IME to the dictionary. The caller passes the version and the changes the user saw.</summary>
    public Task<LocalDictionaryState> ConnectExternalImeAsync(ExternalImeKind kind, DictionaryId dictionary, string? target,
        string? approvedVersion, string fingerprint) => Run(() =>
    {
        var ime = ExternalIme(kind);
        var links = externalStore.Read();
        if (links.Any(link => link.Ime == kind)) throw new InvalidOperationException($"{ime.Name}はすでに接続しています。");
        var link = NewExternalLink(kind, dictionary, target);
        if (PreviewExternal(ime, link).Fingerprint != fingerprint)
            throw new InvalidOperationException("接続の内容が変わりました。件数を確認し直してください。");
        var status = ime.GetStatus();
        if (status.NeedsApproval)
        {
            if (approvedVersion is null || approvedVersion != status.Version)
                throw new InvalidOperationException($"{ime.Name} {status.Version} への書き込みを許可してください。");
            ime.Approve(approvedVersion);
        }
        externalStore.Write([.. links, link]);
        return SyncExternalImes(ToState(ReadDictionaries(), store.Read()), kind, required: true);
    });

    /// <summary>Stops the exchange. The words on both sides stay.</summary>
    public Task DisconnectExternalImeAsync(ExternalImeKind kind) => Run(() =>
    {
        externalStore.Write(externalStore.Read().Where(link => link.Ime != kind).ToArray());
        return true;
    });

    public Task<LocalDictionaryState> SyncExternalImeAsync(ExternalImeKind kind,
        ExternalDeletionDecision decision = ExternalDeletionDecision.Hold) => Run(() =>
    {
        if (externalStore.Read().All(link => link.Ime != kind)) throw new InvalidOperationException($"{ExternalIme(kind).Name}は接続していません。");
        return SyncExternalImes(ToState(ReadDictionaries(), store.Read()), kind, decision, required: true);
    });

    /// <summary>Records that the user has taken the prepared files into the IME.</summary>
    public Task ConfirmExternalHandoverAsync(ExternalImeKind kind) => Run(() =>
    {
        var ime = ExternalIme(kind);
        var links = externalStore.Read();
        var link = links.FirstOrDefault(item => item.Ime == kind) ?? throw new InvalidOperationException($"{ime.Name}は接続していません。");
        if (ime.WritesDirectly) throw new InvalidOperationException($"{ime.Name}には直接反映します。");
        var plan = ExternalSyncPlan.Create(ime, ExternalDictionary(ReadDictionaries().Dictionaries, link), link, null);
        // Words added after the files were written are not in them.
        if ((plan.ToIme.Count, plan.RemoveFromIme.Count) != (link.PendingAdd, link.PendingRemove))
            throw new InvalidOperationException("ファイルを作った後に単語が変わりました。もう一度同期してから取り込んでください。");
        ime.Apply(link.Target, [], []);
        SaveExternalLink(link with { Base = plan.BaseAfterHandover(), PendingAdd = 0, PendingRemove = 0, ChangedAt = DateTimeOffset.UtcNow });
        return true;
    });

    private IExternalIme ExternalIme(ExternalImeKind kind) => externalImes.FirstOrDefault(ime => ime.Kind == kind) ??
        throw new InvalidOperationException("このIMEとの接続は利用できません。");

    private ExternalImeLink NewExternalLink(ExternalImeKind kind, DictionaryId id, string? target)
    {
        var dictionary = ReadDictionaries().Dictionaries.FirstOrDefault(item => item.Id == id) ??
            throw new InvalidOperationException("対象の辞書が見つかりません。");
        target = string.IsNullOrWhiteSpace(target) ? dictionary.Name : target.Trim();
        if (target.Length > 48 || target.Any(char.IsControl)) throw new ArgumentException("接続先の辞書名は48文字以内で指定してください。");
        return new(kind, id, dictionary.Identity, target);
    }

    private ExternalImePreview PreviewExternal(IExternalIme ime, ExternalImeLink link)
    {
        if (!ime.GetStatus().Installed) throw new InvalidOperationException($"このPCに{ime.Name}が見つかりません。");
        var plan = ExternalSyncPlan.Create(ime, ExternalDictionary(ReadDictionaries().Dictionaries, link), link, ime.Read(link.Target, null));
        return new(plan.ToIme.Count, plan.ToDictionary.Count, plan.Unsupported,
            Hash(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { link, plan.ToIme, plan.ToDictionary })));
    }

    private static ImeDictionary ExternalDictionary(IReadOnlyList<ImeDictionary> dictionaries, ExternalImeLink link)
    {
        var dictionary = dictionaries.FirstOrDefault(item => item.Id == link.Dictionary);
        if (dictionary is null || dictionary.Identity != link.Identity)
            throw new InvalidOperationException("接続した辞書を確認できないため、保留しました。");
        if (dictionary.ExcludedEntryCount > 0)
            throw new InvalidOperationException($"「{dictionary.Name}」に、よみまたは表記が空の項目があるため、保留しました。");
        return dictionary;
    }

    private void SaveExternalLink(ExternalImeLink next) =>
        externalStore.Write(externalStore.Read().Select(link => link.Ime == next.Ime ? next : link).ToArray());

    private LocalDictionaryState SyncExternalImes(LocalDictionaryState state, ExternalImeKind? only = null,
        ExternalDeletionDecision decision = ExternalDeletionDecision.Hold, bool required = false)
    {
        IReadOnlyList<ExternalImeLink> links;
        try { links = externalStore.Read(); }
        catch (Exception error) when (!required && error is not OutOfMemoryException)
        {
            return state with { Messages = [.. state.Messages, error.Message] };
        }
        var messages = new List<string>();
        foreach (var link in links.Where(link => only is null || link.Ime == only))
        {
            var next = link;
            try
            {
                (state, next) = SyncExternal(state, link, decision);
                if (next.Held.Count > 0) messages.Add($"{ExternalIme(link.Ime).Name}　{next.Held.Count:N0}語がなくなっています。［ATOK・ほかのIME］で扱いを選んでください。");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                SaveExternalLink(link with { Problem = error.Message });
                if (required) throw;
                messages.Add($"{externalImes.FirstOrDefault(ime => ime.Kind == link.Ime)?.Name}　{error.Message}");
                continue;
            }
            if (!ExternalImeStore.Same(link, next)) SaveExternalLink(next with { ChangedAt = DateTimeOffset.UtcNow });
        }
        return messages.Count == 0 ? state : state with { Messages = [.. state.Messages, .. messages] };
    }

    private (LocalDictionaryState State, ExternalImeLink Link) SyncExternal(LocalDictionaryState state, ExternalImeLink link,
        ExternalDeletionDecision decision)
    {
        var ime = ExternalIme(link.Ime);
        var status = ime.GetStatus();
        if (!status.Installed) throw new InvalidOperationException($"このPCに{ime.Name}が見つかりません。");
        if (status.NeedsApproval)
            throw new InvalidOperationException($"{ime.Name}が{status.Version}に変わったため、保留しました。接続し直して、この版への書き込みを許可してください。");
        var dictionary = ExternalDictionary(state.Dictionaries, link);
        var read = ime.Read(link.Target, link.Stamp);
        var plan = ExternalSyncPlan.Create(ime, dictionary, link, read, decision);

        // Every step can be repeated: the common state is saved last, and words already on both sides are not sent again.
        if (!ime.WritesDirectly || plan.ToIme.Count + plan.RemoveFromIme.Count > 0) ime.Apply(link.Target, plan.ToIme, plan.RemoveFromIme);
        var changes = plan.RemoveFromDictionary.Select(word => new WordChange(word, null))
            .Concat(plan.ToDictionary.Select(word => new WordChange(null, word))).ToArray();
        if (changes.Length > 0) state = EditWords(link.Dictionary, link.Identity, changes) with { Messages = state.Messages };
        return (state, link with
        {
            Base = plan.NextBase, Held = plan.Held, Stamp = read is null ? link.Stamp : read.Stamp, Unsupported = plan.Unsupported, Problem = null,
            PendingAdd = ime.WritesDirectly ? 0 : plan.ToIme.Count, PendingRemove = ime.WritesDirectly ? 0 : plan.RemoveFromIme.Count
        });
    }
}
