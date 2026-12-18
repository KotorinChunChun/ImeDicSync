using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal sealed record SameNameSharePreview(string Name, DictionaryId? Google, bool CreatesGoogle,
    bool AlreadyShared, LinkPreview Preview);

internal sealed record HeldWordsPreview(LinkPreview Preview, string Fingerprint);

internal sealed record SameNamePeerPreview(string Name, DictionaryId? Peer, bool CreatesPeer,
    bool AlreadyShared, LinkPreview Preview);

internal sealed partial class LocalDictionaryService
{
    private static readonly DictionaryId CurrentMicrosoftDictionary = new(ImeKind.Microsoft, "default");

    public Task<LinkPreview> PreviewReplaceLinkAsync(DictionaryId oldGoogle, DictionaryId google,
        DictionaryId microsoft, bool includeExisting) =>
        Run(() => PreviewSelection(new(google, microsoft, oldGoogle, null, includeExisting)));

    public Task<LocalDictionaryState> ReplaceLinkAsync(DictionaryId oldGoogle, DictionaryId google,
        DictionaryId microsoft, bool includeExisting) =>
        Run(() => SaveSelection(new(google, microsoft, oldGoogle, null, includeExisting)));


    public Task<LocalDictionaryState> RemoveLinkAsync(DictionaryId google, DictionaryId expectedMicrosoft) => Run(() =>
    {
        var profile = ReadSettledProfile();
        if (!profile.Links.Any(item => item.Link == new DictionaryLink(google, expectedMicrosoft)))
        {
            throw new InvalidOperationException("同期先が変更されています。同期設定を確認し直してください。");
        }
        shareConfirmation = null;
        var view = ReadDictionaries();
        var updated = ChangeLink(profile, view, google, null, false);
        SaveUnlinkBackups(profile, view, google);
        store.Write(updated);
        return Synchronize(updated);
    });


    public Task<LinkPreview> PreviewNewGoogleShareAsync(string name, bool includeExisting) =>
        PreviewNewPeerAsync(CurrentMicrosoftDictionary, name, includeExisting);

    public Task<LocalDictionaryState> CreateNewGoogleShareAsync(string name, bool includeExisting) =>
        CreateNewPeerAsync(CurrentMicrosoftDictionary, name, includeExisting);

    public Task<LinkPreview> PreviewNewPeerAsync(DictionaryId source, string name, bool includeExisting,
        DictionaryId? previous = null) => Run(() => PreviewSelection(NewPeerSelection(source, name, previous, includeExisting)));

    public Task<LocalDictionaryState> CreateNewPeerAsync(DictionaryId source, string name, bool includeExisting,
        DictionaryId? previous = null) => Run(() => SaveSelection(NewPeerSelection(source, name, previous, includeExisting)));

    public async Task<SameNameSharePreview> PreviewSameNameGoogleShareAsync(DictionaryId microsoft, DictionaryId? oldGoogle,
        bool includeExisting)
    {
        if (microsoft.Ime != ImeKind.Microsoft) throw new ArgumentException("Microsoft IMEの辞書を指定してください。");
        var result = await PreviewSameNamePeerAsync(microsoft, oldGoogle, includeExisting).ConfigureAwait(false);
        return new(result.Name, result.Peer, result.CreatesPeer, result.AlreadyShared, result.Preview);
    }

    public Task<LocalDictionaryState> ShareWithSameNameGoogleAsync(DictionaryId microsoft, DictionaryId? oldGoogle,
        bool includeExisting) => microsoft.Ime == ImeKind.Microsoft
            ? SyncWithSameNamePeerAsync(microsoft, oldGoogle, includeExisting)
            : throw new ArgumentException("Microsoft IMEの辞書を指定してください。");

    public Task<SameNamePeerPreview> PreviewSameNamePeerAsync(DictionaryId source, DictionaryId? previous,
        bool includeExisting) => Run(() =>
    {
        var profile = ReadSettledProfile();
        var view = ReadDictionaries();
        var selection = CheckPeer(profile, view, SelectSameNamePeer(view, source, previous, includeExisting));
        var preview = PreviewSelection(selection, profile, view);
        return new SameNamePeerPreview(RequireModel(view, source).Name,
            selection.NewPeerName is null ? selection.Peer : null, selection.NewPeerName is not null,
            selection.AlreadyShared, preview);
    });

    public Task<LocalDictionaryState> SyncWithSameNamePeerAsync(DictionaryId source, DictionaryId? previous,
        bool includeExisting) => Run(() =>
    {
        var profile = ReadSettledProfile();
        var view = ReadDictionaries();
        return SaveSelection(SelectSameNamePeer(view, source, previous, includeExisting), profile, view);
    });

    private (DictionaryLink Link, string Fingerprint)? heldConfirmation;

    public Task<HeldWordsPreview> PreviewHeldWordsAsync(DictionaryId source, DictionaryId peer) => Run(() =>
    {
        var (link, plan, _, fingerprint) = PlanHeldWords(source, peer);
        heldConfirmation = (link.Link, fingerprint);
        return new HeldWordsPreview(plan.Preview, fingerprint);
    });

    public Task<LocalDictionaryState> IncludeHeldWordsAsync(DictionaryId source, DictionaryId peer) => Run(() =>
    {
        var (link, plan, profile, fingerprint) = PlanHeldWords(source, peer);
        if (heldConfirmation != (link.Link, fingerprint))
            throw new InvalidOperationException("辞書が変わりました。反映件数を確認し直してください。");
        heldConfirmation = null;
        var view = ReadDictionaries();
        SaveChangedPeerBackups(profile, view, PeerSelection(source, peer, null, true));
        var updated = profile with { Pending = plan.Batch };
        store.Write(updated);
        return Synchronize(updated);
    });

    private (LinkState Link, LocalSyncPlan Plan, SyncProfile Profile, string Fingerprint) PlanHeldWords(DictionaryId source, DictionaryId peer)
    {
        var selection = PeerSelection(source, peer, null, true);
        var profile = ReadSettledProfile();
        var view = ReadDictionaries();
        var link = profile.Links.SingleOrDefault(item => item.Link == new DictionaryLink(selection.Google, selection.Microsoft))
            ?? throw new InvalidOperationException("同期先を確認できません。");
        var google = RequireModel(view, link.Link.Google);
        var microsoft = RequireModel(view, link.Link.Microsoft);
        RequireCompleteDictionary(google);
        RequireCompleteDictionary(microsoft);
        if (google.Identity != link.GoogleIdentity || microsoft.Identity != link.MicrosoftIdentity ||
            link.HeldGoogle.Count + link.HeldMicrosoft.Count == 0)
            throw new InvalidOperationException("この同期先に後から同期する既存語はありません。");
        var links = profile.Links.Select(item => item.Link == link.Link ? item with { HeldGoogle = [], HeldMicrosoft = [] } : item).ToArray();
        var plan = new LocalSyncPlan(profile with { Links = links }, view.Dictionaries);
        var fingerprint = Hash(JsonSerializer.SerializeToUtf8Bytes(new { link, google, microsoft, plan.Batch }));
        return (link, plan, profile, fingerprint);
    }

    private static ShareSelection SelectSameNamePeer(DictionaryView view, DictionaryId source, DictionaryId? previous,
        bool includeExisting)
    {
        var model = RequireModel(view, source);
        RequireCompleteDictionary(model);
        if (view.Messages.Count != 0)
            throw new InvalidOperationException("辞書一覧を確認できません。再読込してから同名の同期先を指定してください。");
        var matches = view.Dictionaries.Where(item => item.Id.Ime != source.Ime && item.Name == model.Name).Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("相手のIMEに同名辞書が複数あります。同期先の一覧で辞書を指定してください。");
        if (matches.Length == 1)
        {
            RequireCompleteDictionary(matches[0]);
            return PeerSelection(source, matches[0].Id, previous, includeExisting);
        }
        if (model.Name != model.Name.Trim())
            throw new InvalidOperationException("元の辞書名の先頭または末尾に空白があるため、同名の辞書を作成できません。");
        return NewPeerSelection(source, model.Name, previous, includeExisting);
    }

    public Task<LinkPreview> PreviewLocalPeerAsync(DictionaryId source, DictionaryId peer, DictionaryId? previous,
        bool includeExisting) => Run(() => PreviewSelection(PeerSelection(source, peer, previous, includeExisting)));

    public Task<LocalDictionaryState> SetLocalPeerAsync(DictionaryId source, DictionaryId peer, DictionaryId? previous,
        bool includeExisting) => Run(() => SaveSelection(PeerSelection(source, peer, previous, includeExisting)));

    private static ShareSelection PeerSelection(DictionaryId source, DictionaryId peer, DictionaryId? previous, bool includeExisting)
    {
        if (source.Ime == peer.Ime || previous is not null && (previous.Ime != peer.Ime || previous == peer))
            throw new ArgumentException("別のIMEにある新しい同期先を指定してください。");
        return source.Ime == ImeKind.Microsoft ? new(peer, source, previous, null, includeExisting) :
            new(source, peer, null, null, includeExisting, FromGoogle: true, OldMicrosoft: previous);
    }

    private static ShareSelection CheckPeer(SyncProfile profile, DictionaryView view, ShareSelection selection)
    {
        RequireCompleteDictionary(RequireModel(view, selection.Source));
        if (selection.NewPeerName is not null && view.Messages.Count != 0)
            throw new InvalidOperationException("辞書一覧を読み込めません。新規の同期先を作成する前に再確認してください。");
        if (selection.NewPeerName is null) RequireCompleteDictionary(RequireModel(view, selection.Peer));
        var prior = profile.Links.SingleOrDefault(item => item.Link.Google == selection.Google);
        if (selection.OldMicrosoft is { } expected && prior?.Link.Microsoft != expected)
            throw new InvalidOperationException("元の同期相手が変わりました。同期設定を読み直してください。");
        if (selection.NewPeerName is null && prior?.Link.Microsoft == selection.Microsoft)
        {
            if (prior.MicrosoftIdentity != RequireModel(view, selection.Microsoft).Identity ||
                prior.GoogleIdentity != RequireModel(view, selection.Google).Identity)
                throw new InvalidOperationException("同期中の辞書の実体が変わりました。同期設定を確認してください。");
            return selection.OldGoogle is null ? selection with { AlreadyShared = true } : selection;
        }
        if (prior is not null && selection.OldMicrosoft is null ||
            selection.FromGoogle && profile.Links.Any(item => item.Link.Microsoft == selection.Microsoft))
            throw new InvalidOperationException("選んだ辞書はすでに同期中です。同期設定を読み直し、未同期の相手を選んでください。");
        return selection;
    }

    private ShareConfirmation? shareConfirmation;

    private static ShareSelection NewPeerSelection(DictionaryId source, string name, DictionaryId? previous, bool includeExisting)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(name) > 300)
        {
            throw new ArgumentException("辞書名は空欄と制御文字を避け、UTF-8で300バイト以内にしてください。");
        }
        // Only the preview uses this ID. Creation reserves a unique ID in the lifecycle journal.
        var peer = new DictionaryId(source.Ime == ImeKind.Google ? ImeKind.Microsoft : ImeKind.Google, "0");
        return PeerSelection(source, peer, previous, includeExisting) with { NewPeerName = name };
    }

    private LinkPreview PreviewSelection(ShareSelection selection) =>
        PreviewSelection(selection, ReadSettledProfile(), ReadDictionaries());

    private LinkPreview PreviewSelection(ShareSelection selection, SyncProfile profile, DictionaryView view)
    {
        selection = CheckPeer(profile, view, selection);
        var planView = PrepareSharePreview(view, selection);
        var (_, _, preview) = PlanFirstShare(profile, planView, selection);
        shareConfirmation = new ShareConfirmation(selection, ShareFingerprint(view, selection), ShareLinkFingerprint(profile, selection), preview);
        return preview;
    }

    private LocalDictionaryState SaveSelection(ShareSelection selection) =>
        SaveSelection(selection, ReadSettledProfile(), ReadDictionaries());

    private LocalDictionaryState SaveSelection(ShareSelection selection, SyncProfile profile, DictionaryView view)
    {
        selection = CheckPeer(profile, view, selection);
        var planView = PrepareSharePreview(view, selection);
        var (updated, batch, preview) = PlanFirstShare(profile, planView, selection);
        if (shareConfirmation != new ShareConfirmation(selection, ShareFingerprint(view, selection), ShareLinkFingerprint(profile, selection), preview))
        {
            throw new InvalidOperationException("辞書の内容または同期設定が変わりました。反映件数を確認し直してください。");
        }
        shareConfirmation = null;

        if (selection.AlreadyShared && selection.OldGoogle is null)
        {
            return ToState(view, profile);
        }

        if (selection.NewPeerName is { } name)
        {
            var creation = PlanCreate(profile, view, selection.Peer.Ime, name, share: false, allowExisting: false)!;
            var intent = new NewPeerSyncIntent(selection.Source, selection.Previous, selection.IncludeExisting,
                ShareFingerprint(view, selection), ShareLinkFingerprint(profile, selection), preview);
            return StartDictionaryOperation(profile, creation with { NewPeerSync = intent });
        }
        SaveChangedPeerBackups(profile, view, selection);
        store.Write(updated with { Pending = batch });
        return Synchronize(store.Read());
    }

    private void SaveChangedPeerBackups(SyncProfile profile, DictionaryView view, ShareSelection selection, Guid? operation = null)
    {
        var currentPeer = profile.Links.SingleOrDefault(item => item.Link.Google == selection.Google)?.Link.Microsoft;
        if (selection.OldGoogle is not null || currentPeer is not null && currentPeer != selection.Microsoft)
        {
            var affected = view.Dictionaries.Where(item => item.Id == selection.Microsoft || item.Id == currentPeer ||
                item.Id == selection.OldGoogle || item.Id == selection.Google);
            SaveDictionaryBackups(DictionaryBackupReason.SharingChanged, affected, operation);
        }
    }

    private SyncProfile ApplyNewPeerCreation(SyncProfile profile, ManagedDictionary member, NewPeerSyncIntent intent)
    {
        var draft = NewPeerSelection(intent.Source, member.Name, intent.Previous, intent.IncludeExisting);
        DictionaryView ReadForCreation()
        {
            var snapshot = ReadDictionaries();
            if (snapshot.Messages.Count != 0)
                throw new IOException("同期先の作成に必要な辞書を読み取れません。再読込してから再試行してください。");
            return snapshot;
        }

        bool MatchesDraft(DictionaryView snapshot) =>
            ShareFingerprint(snapshot, draft) == intent.DictionaryFingerprint &&
            ShareLinkFingerprint(profile, draft) == intent.LinkFingerprint &&
            !snapshot.Dictionaries.Any(item => item.Id.Ime == member.Id.Ime && item.Id != member.Id && item.Name == member.Name);

        void Cancel(DictionaryView snapshot)
        {
            // A previous attempt may already have created this ID. Leave that dictionary available on its own.
            if (snapshot.Dictionaries.Any(item => item.Id == member.Id && item.Name == member.Name))
                profile = profile with { ManagedDictionaries = [.. profile.ManagedDictionaries, member] };
            store.Write(profile with { DictionaryOperation = null });
            throw new InvalidOperationException("作成中に辞書の内容または同期設定が変わりました。同期先を確認し直してください。");
        }

        var view = ReadForCreation();
        if (!MatchesDraft(view)) Cancel(view);
        // A prior attempt may have created the native ID before its acknowledgement was recorded.
        // A user may subsequently rename the dictionary or register words in it.
        if (!view.Dictionaries.Any(item => item.Id == member.Id))
        {
            LifecycleProvider(member.Id).EnsureDictionary(member.Id, member.Name);
            view = ReadForCreation();
        }
        var created = RequireModel(view, member.Id);
        if (!MatchesDraft(view) || created.Name != member.Name || created.Words.Count != 0 || created.ExcludedEntryCount != 0)
            Cancel(view);
        var selection = PeerSelection(intent.Source, member.Id, intent.Previous, intent.IncludeExisting);
        selection = CheckPeer(profile, view, selection);
        var actual = PlanFirstShare(profile, view, selection);
        if (actual.Preview != intent.Preview) Cancel(view);
        SaveChangedPeerBackups(profile, view, selection, member.Group);
        // Commit the link and its first word batch together after reading back the native dictionary.
        profile = actual.Profile with { DictionaryOperation = null, Pending = actual.Batch,
            ManagedDictionaries = [.. profile.ManagedDictionaries, member] };
        store.Write(profile);
        return profile;
    }

    private void SaveUnlinkBackups(SyncProfile profile, DictionaryView view, DictionaryId google)
    {
        var current = profile.Links.SingleOrDefault(item => item.Link.Google == google)?.Link;
        if (current is not null)
        {
            // Unlinking must remain available if a dictionary was removed or cannot be read.
            SaveDictionaryBackups(DictionaryBackupReason.SharingChanged, view.Dictionaries.Where(item =>
                item.ExcludedEntryCount == 0 && (item.Id == current.Google || item.Id == current.Microsoft)));
        }
    }

    private static DictionaryView PrepareSharePreview(DictionaryView view, ShareSelection selection)
    {
        if (selection.NewPeerName is not { } name) return view;
        if (view.Dictionaries.Any(item => item.Id.Ime == selection.Peer.Ime && item.Name == name))
            throw new InvalidOperationException("同名の辞書があります。同期先の一覧から選択してください。");
        return new DictionaryView([.. view.Dictionaries, new ImeDictionary(selection.Peer, name, [], "preview")],
            view.Messages);
    }

    private static (SyncProfile Profile, PendingSync Batch, LinkPreview Preview) PlanFirstShare(
        SyncProfile profile, DictionaryView view, ShareSelection selection)
    {
        if (selection.OldGoogle is { } oldGoogle)
        {
            if (oldGoogle == selection.Google ||
                !profile.Links.Any(item => item.Link == new DictionaryLink(oldGoogle, selection.Microsoft)))
            {
                throw new InvalidOperationException("変更元の同期先を確認できません。");
            }
            if (!selection.AlreadyShared &&
                profile.Links.Any(item => item.Link.Google == selection.Google && item.Link.Microsoft == selection.Microsoft))
            {
                throw new InvalidOperationException("選んだGoogle日本語入力辞書は、すでにこの辞書と同期しています。");
            }
            profile = ChangeLink(profile, view, oldGoogle, null, false);
        }

        if (selection.AlreadyShared)
        {
            return (profile, new PendingSync([], profile.Links, profile.Retained), new LinkPreview(0, 0, 0));
        }

        var updated = ChangeLink(profile, view, selection.Google, selection.Microsoft, selection.IncludeExisting);
        var link = updated.Links.Single(item => item.Link.Google == selection.Google);

        // The user explicitly chose this peer for initial copies. Regular automatic sync still
        // asks the user where to send later unassigned words when there are multiple Google peers.
        var retained = selection.IncludeExisting
            ? updated.Retained.Where(item => item.PreviousLink.Microsoft != selection.Microsoft).ToArray()
            : updated.Retained;
        var plan = new LocalSyncPlan(updated with { Links = [link], Retained = retained }, view.Dictionaries);
        var batch = plan.Batch with
        {
            NextLinks = updated.Links.Select(item => item.Link == link.Link ? plan.Batch.NextLinks.Single() : item).ToArray(),
            NextRetained = updated.Retained
        };
        return (updated, batch, plan.Preview);
    }

    private static string ShareFingerprint(DictionaryView view, ShareSelection selection)
    {
        var dictionaries = view.Dictionaries.Where(item => item.Id == selection.Source || item.Id == selection.Previous ||
            selection.NewPeerName is null && item.Id == selection.Peer);
        return Hash(JsonSerializer.SerializeToUtf8Bytes(dictionaries.OrderBy(item => item.Id.Ime)
            .ThenBy(item => item.Id.Value, StringComparer.Ordinal)));
    }

    private static string ShareLinkFingerprint(SyncProfile profile, ShareSelection selection)
    {
        var links = profile.Links.Where(item => item.Link.Microsoft == selection.Microsoft ||
            item.Link.Google == selection.Google || item.Link.Google == selection.OldGoogle || item.Link.Microsoft == selection.OldMicrosoft)
            .OrderBy(item => item.Link.Google.Value, StringComparer.Ordinal)
            .Select(item => new { item.Link, item.GoogleIdentity, item.MicrosoftIdentity });
        return Hash(JsonSerializer.SerializeToUtf8Bytes(links));
    }

    private sealed record ShareSelection(DictionaryId Google, DictionaryId Microsoft, DictionaryId? OldGoogle,
        string? NewPeerName, bool IncludeExisting, bool AlreadyShared = false, bool FromGoogle = false, DictionaryId? OldMicrosoft = null)
    {
        public DictionaryId Source => FromGoogle ? Google : Microsoft;
        public DictionaryId Peer => FromGoogle ? Microsoft : Google;
        public DictionaryId? Previous => FromGoogle ? OldMicrosoft : OldGoogle;
    }
    private sealed record ShareConfirmation(ShareSelection Selection, string Fingerprint, string LinkFingerprint, LinkPreview Preview);

    private static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
}
