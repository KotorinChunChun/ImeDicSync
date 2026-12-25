using System.Globalization;

namespace ImeSync;

internal sealed partial class CliCommands(LocalDictionaryService service, TextReader input, bool hasStandardInput,
    IStartupRegistration? startupRegistration = null)
{
    private const string IncludeExisting = "include-existing";
    private const string MatchVariant = "match-variant";

    public async Task<object> ExecuteAsync(string[] args)
    {
        var remaining = args[1..];
        return args[0] switch
        {
            "status" => await StatusAsync(remaining, false),
            "dictionaries" => await DictionariesAsync(remaining),
            "backups" => await BackupsAsync(remaining),
            "repair" => await RepairAsync(remaining),
            "parts" => await PartsAsync(remaining),
            "words" => await WordsAsync(remaining),
            "share" => await ShareAsync(remaining),
            "sync" when remaining.Length > 0 && !remaining[0].StartsWith('-') => await ShareAsync(remaining),
            "sync" => await SyncAsync(remaining),
            "cloud" => await CloudAsync(remaining),
            "startup" => Startup(remaining),
            "preferences" => await PreferencesAsync(remaining),
            "tool" => await OpenToolAsync(remaining),
            "external" => await ExternalAsync(remaining),
            "google" => await GoogleAsync(remaining),
            _ => throw new CliUsageException("コマンドを確認してください。help で一覧を表示できます。")
        };
    }

    private StartupStatus Startup(string[] args)
    {
        var options = new CliArguments(args);
        options.RequireCount(1);
        var registration = startupRegistration ?? new StartupRegistration(AppContext.BaseDirectory);
        return options[0] switch
        {
            "status" => registration.GetStatus(),
            "enable" => registration.SetEnabled(true),
            "disable" => registration.SetEnabled(false),
            _ => throw new CliUsageException("startup では status、enable、disable を指定してください。")
        };
    }

    private async Task<object> StatusAsync(string[] args, bool dictionariesOnly)
    {
        var options = new CliArguments(args);
        options.RequireCount(0, dictionariesOnly ? 1 : 0);
        ImeKind? kind = options.Values.Count == 1 ? Ime(options[0]) : null;
        var state = await service.RefreshAsync();
        return DictionarySummary(state, kind);
    }


    private async Task<object> DictionariesAsync(string[] args)
    {
        if (args is ["hold", ..])
        {
            return await HoldAsync(args[1..]);
        }
        if (args is ["export", ..])
        {
            return await ExportAsync(args[1..]);
        }
        if (args is ["create", ..])
        {
            var options = new CliArguments(args[1..], flags: ["single"]);
            options.RequireCount(2);
            return DictionarySummary(await service.CreateDictionaryAsync(Ime(options[0]), options[1], !options.Has("single")), null);
        }
        if (args is ["delete", ..])
        {
            var options = new CliArguments(args[1..], ["confirm"], ["only"]);
            options.RequireCount(1);
            var id = Dictionary(options[0]);
            bool includeCompanion = !options.Has("only");
            var targets = await service.PreviewDeleteDictionaryAsync(id, includeCompanion);
            var affected = targets.Select(item => new { id = Key(item.Id), ime = ImeName(item.Id.Ime), item.Name, item.WordCount, item.PendingChangeCount }).ToArray();
            string confirmation = Fingerprint(targets.Select(item => new { Id = Key(item.Id), item.Fingerprint }).ToArray());
            if (options.Get("confirm") is not { } expected)
            {
                return new { applied = false, targets = affected, confirmation };
            }
            if (!string.Equals(expected, confirmation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("削除対象が変わりました。dictionaries delete で対象を確認し直してください。");
            }
            var deletion = await service.DeleteDictionaryAsync(id, includeCompanion, targets);
            return new { applied = true, targets = affected, summary = DictionarySummary(deletion, null) };
        }
        if (args is ["import", ..])
        {
            var options = new CliArguments(args[1..], ["into", "name", "confirm"], ["sync", "share"]);
            options.RequireCount(3);
            var source = Ime(options[0]);
            var targetIme = Ime(options[2]);
            var target = options.Get("into") is { } id ? Dictionary(id, targetIme) : null;
            string? name = options.Get("name");
            bool synchronize = options.Has("sync") || options.Has("share");
            if ((target is null) == string.IsNullOrWhiteSpace(name) || (target is not null && synchronize))
            {
                throw new CliUsageException("既存辞書には --into、新規辞書には --name を指定してください。--sync は新規作成時に使えます。");
            }
            var preview = await service.PreviewImportAsync(source, options[1], targetIme, target);
            string confirmation = Fingerprint(new
            {
                source, path = Path.GetFullPath(options[1]), targetIme, target, name, share = synchronize, preview.Fingerprint
            });
            if (options.Get("confirm") is not { } expected)
            {
                return new { applied = false, preview, confirmation };
            }
            if (!string.Equals(expected, confirmation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("取込元、取込先、またはオプションが変わりました。取り込みの内容を確認し直してください。");
            }
            var result = await service.ImportDictionaryAsync(source, options[1], targetIme, target, name,
                synchronize, preview.Fingerprint);
            return new { applied = true, result.Preview, summary = DictionarySummary(result.State, null) };
        }
        if (args is ["copy", ..])
            return await CopyDictionaryWordsAsync(args[1..]);
        if (args is ["move", ..])
            return await CopyDictionaryWordsAsync(args[1..], move: true);
        if (args is ["copy-dic", ..])
        {
            var options = new CliArguments(args[1..], ["google", "confirm"], [IncludeExisting]);
            options.RequireCount(2);
            var google = options.Get("google") is { } id ? Dictionary(id, ImeKind.Google) : null;
            if (google is null && options.Has(IncludeExisting))
            {
                throw new CliUsageException("--include-existing を使う場合は --google で同期先を指定してください。");
            }
            bool includeExisting = options.Has(IncludeExisting);
            if (google is null)
            {
                if (options.Has("confirm"))
                {
                    throw new CliUsageException("--confirm は --google で同期先を指定した場合に使います。");
                }
                return DictionarySummary(await service.CopyMicrosoftDictionaryAsync(options[0], options[1], null), null);
            }
            var preview = await service.PreviewCopyMicrosoftDictionaryAsync(options[0], options[1], google, includeExisting);
            if (options.Get("confirm") is not { } confirmation)
            {
                return new { applied = false, preview, confirmation = preview.Fingerprint };
            }
            var copied = await service.CopyMicrosoftDictionaryAsync(options[0], options[1], google, includeExisting, confirmation);
            return new { applied = true, preview, summary = DictionarySummary(copied, null) };
        }
        if (args is ["path", ..])
        {
            var options = new CliArguments(args[1..]);
            options.RequireCount(1);
            var id = Dictionary(options[0], ImeKind.Microsoft);
            var path = await service.GetMicrosoftDictionaryPathAsync(id)
                ?? throw new InvalidOperationException("この辞書には純正辞書ツールで開ける .dic ファイルがありません。");
            return new { id = Key(id), path };
        }
        return await StatusAsync(args, true);
    }

    private static string Fingerprint<T>(T value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value)));


    private async Task<object> PartsAsync(string[] args)
    {
        var options = new CliArguments(args);
        options.RequireCount(1);
        var kind = Ime(options[0]);
        return new { ime = ImeName(kind), parts = await service.GetPartsOfSpeechAsync(kind) };
    }

    private async Task<object> WordsAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        return command switch
        {
            "list" => await ListWordsAsync(remaining),
            "search" => await SearchWordsAsync(remaining),
            "batch" => await BatchWordsAsync(remaining),
            "add" => await ChangeWordAsync(remaining, command, ["comment", "variant"]),
            "edit" => await ChangeWordAsync(remaining, command, [MatchVariant, "reading", "surface", "pos", "comment", "variant"]),
            "delete" => await ChangeWordAsync(remaining, command, [MatchVariant]),
            _ => throw new CliUsageException("words では list、add、edit、delete を指定してください。")
        };
    }

    private async Task<object> ListWordsAsync(string[] args)
    {
        var options = new CliArguments(args, ["search"]);
        options.RequireCount(1);
        var state = await service.RefreshAsync();
        var dictionary = FindDictionary(state, Dictionary(options[0]));
        string? search = options.Get("search");
        var query = DictionarySearch.Normalize(search ?? "");
        var words = search is null ? dictionary.Words : dictionary.Words.Where(word =>
            DictionarySearch.Matches(word, "", query)).ToArray();
        return new
        {
            dictionary = Key(dictionary.Id), count = words.Count,
            words = words.Select(word => new { word.Reading, word.Surface, word.PartOfSpeech, word.Comment,
                word.Variant, copyId = LocalDictionaryService.CopyWordId(word) }),
            state.Messages
        };
    }

    private async Task<object> ChangeWordAsync(string[] args, string command, string[] valueOptions)
    {
        var options = new CliArguments(args, valueOptions);
        options.RequireCount(4);
        var id = Dictionary(options[0]);
        uint position = Part(options[3]);
        var dictionary = FindDictionary(await service.RefreshAsync(), id);
        var previous = command == "add" ? null : FindWord(dictionary, options[1], options[2], position, options.Get(MatchVariant));

        DictionaryWord? after = command switch
        {
            "add" => new DictionaryWord(options[1], options[2], position, options.Get("comment") ?? "", options.Get("variant") ?? ""),
            "edit" => EditWord(previous!, options),
            _ => null
        };
        if (after is not null)
        {
            after = DictionaryWordFormat.ForWrite(id.Ime, after);
        }
        var state = await service.EditAsync(id, new WordChange(previous, after), dictionary.Identity);
        var saved = FindDictionary(state, id);
        bool written = after is null ? !saved.Words.Contains(previous!) :
            saved.Words.Contains(after) && (previous is null || previous == after || !saved.Words.Contains(previous));
        if (!written)
        {
            throw new InvalidOperationException(state.Messages.FirstOrDefault()
                ?? "辞書を読み直しましたが、指定の変更を確認できません。");
        }
        return new { dictionary = Key(id), action = command, wordCount = saved.Words.Count, state.Messages };
    }

    private static DictionaryWord EditWord(DictionaryWord previous, CliArguments options)
    {
        if (!new[] { "reading", "surface", "pos", "comment", "variant" }.Any(options.Has))
        {
            throw new CliUsageException("編集する項目を指定してください。");
        }
        return new DictionaryWord(
            options.Get("reading") ?? previous.Reading,
            options.Get("surface") ?? previous.Surface,
            options.Get("pos") is { } part ? Part(part) : previous.PartOfSpeech,
            options.Get("comment") ?? previous.Comment,
            options.Get("variant") ?? previous.Variant);
    }


    private async Task<object> ShareAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        bool sameName = command is "same-name-preview" or "same-name";
        bool selectPeer = command is "select-preview" or "select";
        bool newPeer = command is "new-peer" or "new-peer-preview" or "new-google" or "new-google-preview";
        var flags = sameName || selectPeer || newPeer || command is "set" or "preview" or "replace" or "replace-preview"
            ? new[] { IncludeExisting } : [];
        bool canReplace = sameName || selectPeer || command is "new-peer-preview" or "new-peer";
        var options = new CliArguments(remaining, valueOptions: canReplace ? ["replace"] : command == "include-held" ? ["confirm"] : [], flags: flags);
        bool includeExisting = options.Has(IncludeExisting);
        switch (command)
        {
            case "list":
                options.RequireCount(0);
                var state = await service.RefreshAsync();
                return new { links = Links(state), state.Messages };
            case "candidates":
                options.RequireCount(1);
                state = await service.RefreshAsync();
                var source = FindDictionary(state, Dictionary(options[0]));
                var otherIme = source.Id.Ime == ImeKind.Microsoft ? ImeKind.Google : ImeKind.Microsoft;
                return new { source = Key(source.Id), candidates = state.AvailableLocalPeers(otherIme)
                    .Select(item => new { id = Key(item.Id), item.Name }), state.Messages };
            case "include-held":
                options.RequireCount(2);
                var heldSource = Dictionary(options[0]);
                var heldPeer = Dictionary(options[1]);
                var held = await service.PreviewHeldWordsAsync(heldSource, heldPeer);
                if (options.Get("confirm") is not { } heldExpected)
                    return new { applied = false, held.Preview, confirmation = held.Fingerprint };
                if (heldExpected != held.Fingerprint)
                    throw new InvalidOperationException("辞書が変わりました。同期内容を確認し直してください。");
                return DictionarySummary(await service.IncludeHeldWordsAsync(heldSource, heldPeer), null);
            case "select-preview":
            case "select":
                options.RequireCount(2);
                var sourceId = Dictionary(options[0]);
                var targetId = Dictionary(options[1]);
                var previous = options.Get("replace") is { } prior ? Dictionary(prior, targetId.Ime) : null;
                var peerPreview = await service.PreviewLocalPeerAsync(sourceId, targetId, previous, includeExisting);
                if (command == "select-preview")
                    return new { source = Key(sourceId), target = Key(targetId), includeExisting, preview = peerPreview };
                var selectedPair = await service.SetLocalPeerAsync(sourceId, targetId, previous, includeExisting);
                return new { links = Links(selectedPair), selectedPair.Messages };
            case "preview":
            case "set":
                options.RequireCount(2);
                var google = Dictionary(options[0], ImeKind.Google);
                var microsoft = Dictionary(options[1], ImeKind.Microsoft);
                var preview = await service.PreviewLinkAsync(google, microsoft, includeExisting);
                if (command == "preview")
                {
                    return new { google = Key(google), microsoft = Key(microsoft), includeExisting, preview };
                }
                var result = await service.SetLinkAsync(google, microsoft, includeExisting);
                return new { links = Links(result), result.Messages };
            case "replace-preview":
            case "replace":
                options.RequireCount(3);
                var oldGoogle = Dictionary(options[0], ImeKind.Google);
                google = Dictionary(options[1], ImeKind.Google);
                microsoft = Dictionary(options[2], ImeKind.Microsoft);
                preview = await service.PreviewReplaceLinkAsync(oldGoogle, google, microsoft, includeExisting);
                if (command == "replace-preview")
                {
                    return new { oldGoogle = Key(oldGoogle), google = Key(google), microsoft = Key(microsoft), includeExisting, preview };
                }
                result = await service.ReplaceLinkAsync(oldGoogle, google, microsoft, includeExisting);
                return new { links = Links(result), result.Messages };
            case "new-google-preview":
            case "new-google":
            case "new-peer-preview":
            case "new-peer":
                return await NewPeerAsync(command, options, includeExisting);
            case "same-name-preview":
            case "same-name":
                options.RequireCount(1);
                sourceId = Dictionary(options[0]);
                bool fromGoogle = sourceId.Ime == ImeKind.Google;
                DictionaryId? former = options.Get("replace") is { } peer
                    ? Dictionary(peer, fromGoogle ? ImeKind.Microsoft : ImeKind.Google) : null;
                var target = await service.PreviewSameNamePeerAsync(sourceId, former, includeExisting);
                if (command == "same-name-preview")
                {
                    string? peerId = target.Peer is null ? null : Key(target.Peer);
                    string? previousId = former is null ? null : Key(former);
                    return new
                    {
                        source = Key(sourceId), peer = peerId, previous = previousId, target.CreatesPeer,
                        microsoft = fromGoogle ? peerId : Key(sourceId),
                        google = fromGoogle ? Key(sourceId) : peerId,
                        oldGoogle = fromGoogle ? null : previousId, oldMicrosoft = fromGoogle ? previousId : null,
                        createsGoogle = !fromGoogle && target.CreatesPeer,
                        createsMicrosoft = fromGoogle && target.CreatesPeer,
                        target.Name,
                        target.AlreadyShared,
                        includeExisting,
                        target.Preview
                    };
                }
                return DictionarySummary(await service.SyncWithSameNamePeerAsync(sourceId, former, includeExisting), null);
            case "remove":
                options.RequireCount(1, 2);
                LocalDictionaryState removed;
                if (options.Values.Count == 1)
                    removed = await service.SetLinkAsync(Dictionary(options[0], ImeKind.Google), null, false);
                else
                {
                    sourceId = Dictionary(options[0]);
                    var msFirst = sourceId.Ime == ImeKind.Microsoft;
                    var partner = Dictionary(options[1], msFirst ? ImeKind.Google : ImeKind.Microsoft);
                    removed = await service.RemoveLinkAsync(msFirst ? partner : sourceId, msFirst ? sourceId : partner);
                }
                return new { links = Links(removed), removed.Messages };
            case "conflicts":
            case "pending":
                options.RequireCount(0);
                return LocalDecisionSummary(await service.SyncLocalAsync());
            case "resolve":
                options.RequireCount(2);
                return LocalDecisionSummary(await service.ResolveLocalConflictAsync(options[0], Ime(options[1])));
            case "route":
                options.RequireCount(2);
                return LocalDecisionSummary(await service.RouteLocalWordAsync(options[0], Dictionary(options[1], ImeKind.Google)));
            case "default":
                options.RequireCount(1, 2);
                return LocalDecisionSummary(await service.SetDefaultLocalDestinationAsync(
                    Dictionary(options[0], ImeKind.Microsoft),
                    options.Values.Count == 2 ? Dictionary(options[1], ImeKind.Google) : null));
            default:
                throw new CliUsageException("sync の操作名を確認してください。help で一覧を表示できます。");
        }
    }

    private async Task<object> NewPeerAsync(string command, CliArguments options, bool includeExisting)
    {
        bool useDefault = command is "new-google" or "new-google-preview";
        options.RequireCount(useDefault ? 1 : 2);
        var source = useDefault ? new DictionaryId(ImeKind.Microsoft, "default") : Dictionary(options[0]);
        string name = options[useDefault ? 0 : 1];
        var previous = options.Get("replace") is { } old
            ? Dictionary(old, source.Ime == ImeKind.Microsoft ? ImeKind.Google : ImeKind.Microsoft) : null;
        var preview = await service.PreviewNewPeerAsync(source, name, includeExisting, previous);
        if (command.EndsWith("-preview", StringComparison.Ordinal))
            return new { source = Key(source), previous = previous is null ? null : Key(previous), name, includeExisting, preview };
        return DictionarySummary(await service.CreateNewPeerAsync(source, name, includeExisting, previous), null);
    }

    private static object LocalDecisionSummary(LocalDictionaryState state) => new
    {
        conflicts = state.LocalConflicts.Select(item => new
        {
            item.Id,
            googleDictionary = Key(item.Link.Google),
            microsoftDictionary = Key(item.Link.Microsoft),
            item.Original,
            item.Google,
            item.Microsoft
        }).ToArray(),
        unassigned = state.UnassignedWords.Select(item => new
        {
            item.Id,
            microsoft = Key(item.Microsoft),
            item.Word,
            googleDestinations = item.GoogleDestinations.Select(Key).ToArray()
        }).ToArray(),
        defaults = state.DefaultGoogleDestinations.Select(item => new
        {
            microsoft = Key(item.Microsoft),
            google = Key(item.Google)
        }).ToArray(),
        state.Messages
    };


    private async Task<object> SyncAsync(string[] args)
    {
        var options = new CliArguments(args, flags: ["local"]);
        options.RequireCount(0);
        var state = options.Has("local") ? await service.SyncLocalAsync() : await service.SyncAsync();
        return DictionarySummary(state, null);
    }

    private async Task<object> CloudAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        if (command == "github")
        {
            return await GitHubAsync(remaining);
        }
        if (command == "join")
        {
            return await CloudJoinAsync(remaining);
        }
        if (command == "encryption")
        {
            return await CloudEncryptionAsync(remaining);
        }
        var options = command switch
        {
            "connect" => new CliArguments(remaining, ["branch"], ["token-stdin"]),
            "link" => new CliArguments(remaining, flags: [IncludeExisting]),
            "conflicts" => new CliArguments(remaining, flags: ["show-words"]),
            "word-status" => new CliArguments(remaining, [MatchVariant]),
            "resume" => new CliArguments(remaining, ["confirm"], ["include-changes"]),
            "device-name" => new CliArguments(remaining, ["name"]),
            _ => new CliArguments(remaining)
        };
        switch (command)
        {
            case "status":
            case "connections":
                options.RequireCount(0);
                return CloudSummary(await service.GetCloudStateAsync());
            case "connect":
                return await ConnectAsync(options);
            case "activate":
                options.RequireCount(1);
                return CloudSummary(await service.ActivateCloudConnectionAsync(options[0]));
            case "pause":
                options.RequireCount(0);
                return CloudSummary(await service.PauseCloudAsync());
            case "stop":
                options.RequireCount(0);
                return CloudSummary(await service.ActivateCloudConnectionAsync(null));
            case "resume":
                options.RequireCount(0);
                if (options.Has("include-changes") && options.Get("confirm") is null)
                    return await service.PreviewResumeCloudAsync();
                return CloudSummary(await service.ResumeCloudAsync(options.Has("include-changes"), options.Get("confirm")));
            case "device-id":
                options.RequireCount(0);
                return new { deviceId = await service.GetCurrentDeviceIdAsync() };
            case "device-name":
                options.RequireCount(1);
                var aliases = await service.SetDeviceAliasAsync(options[0], options.Get("name"));
                return new { deviceId = options[0], name = aliases.DeviceAliases.GetValueOrDefault(options[0]) };
            case "link":
                options.RequireCount(2);
                return CloudSummary(await service.SetCloudBindingAsync(Dictionary(options[0]), options[1], options.Has(IncludeExisting)));
            case "unlink":
                options.RequireCount(1);
                return CloudSummary(await service.SetCloudBindingAsync(Dictionary(options[0]), null, false));
            case "conflicts":
                options.RequireCount(0);
                var current = await service.GetCloudStateAsync();
                return new { conflicts = Conflicts(current, options.Has("show-words")), current.Messages };
            case "resolve":
                options.RequireCount(3);
                return CloudSummary(await service.ResolveCloudConflictAsync(options[0], Id(options[1]), Id(options[2])));
            case "word-status":
                options.RequireCount(4);
                var status = await service.GetWordSyncStatusAsync(Dictionary(options[0]),
                    new DictionaryWord(options[1], options[2], Part(options[3]), Variant: options.Get(MatchVariant) ?? ""));
                return new
                {
                    stages = status.Stages.Select(stage => new
                    {
                        stage.SyncName, stage.Site, stage.Device, stage.DeviceId, stage.DeviceAlias, ime = stage.Ime is { } ime ? ImeName(ime) : null,
                        stage.Status, stage.ConfirmedAt, stage.Deleted
                    }),
                    status.Messages
                };
            default:
                throw new CliUsageException("cloud のサブコマンドを確認してください。help で一覧を表示できます。");
        }
    }

    private async Task<object> GoogleAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        var options = new CliArguments(remaining, ["confirm"]);
        options.RequireCount(0);
        var state = await service.GetGoogleToolStateAsync()
            ?? throw new InvalidOperationException("Google日本語入力の辞書を利用できません。");
        switch (command)
        {
            case "version":
                return GoogleSummary(state, applied: false);
            case "approve-version":
                if (state.WriteAllowed || !state.Found)
                {
                    return GoogleSummary(state, applied: false);
                }
                if (options.Get("confirm") is not { } confirm)
                {
                    return new
                    {
                        state.Version, state.Tested, state.Approved, state.WriteAllowed, state.Summary, applied = false,
                        confirm = state.Version,
                        next = "未確認の版での書き込みを許可するには --confirm に表示した版を指定してください。"
                    };
                }
                return GoogleSummary(await service.ApproveGoogleVersionAsync(confirm), applied: true);
            default:
                throw new CliUsageException("google version または google approve-version を指定してください。");
        }
    }

    private static object GoogleSummary(GoogleToolState state, bool applied) => new
    {
        state.Found, state.Version, state.Tested, state.Approved, state.WriteAllowed, state.Summary, applied
    };

    private async Task<object> CloudEncryptionAsync(string[] args)
    {
        var options = new CliArguments(args);
        if (options.Values.Count == 0)
        {
            return EncryptionSummary(await service.GetCloudEncryptionAsync());
        }
        options.RequireCount(1);
        if (options[0] is not ("enable" or "unlock"))
        {
            throw new CliUsageException("cloud encryption [enable|unlock] と指定してください。");
        }
        if (!hasStandardInput)
        {
            throw new CliUsageException("パスフレーズは標準入力から1行で渡してください。");
        }
        string passphrase = await input.ReadLineAsync() ?? "";
        if (passphrase.Length == 0)
        {
            throw new CliUsageException("標準入力にパスフレーズがありません。");
        }
        return EncryptionSummary(options[0] == "enable"
            ? await service.EnableCloudEncryptionAsync(passphrase)
            : await service.UnlockCloudEncryptionAsync(passphrase));
    }

    private static object EncryptionSummary(CloudEncryptionStatus status) => new
    {
        status.Available, status.Encrypted, status.Unlocked, status.CanEnable, status.Summary
    };

    private async Task<object> GitHubAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        var options = new CliArguments(remaining);
        var setup = new GitHubSetup();
        switch (command)
        {
            case "login":
                options.RequireCount(0);
                using (var cancellation = new CancellationTokenSource())
                {
                    ConsoleCancelEventHandler cancel = (_, eventArgs) =>
                    {
                        eventArgs.Cancel = true;
                        cancellation.Cancel();
                    };
                    Console.CancelKeyPress += cancel;
                    try
                    {
                        var challenge = await setup.BeginAsync(cancellation.Token);
                        Console.Error.WriteLine($"ブラウザーで {challenge.VerificationUri.AbsoluteUri} を開き、コード {challenge.UserCode} を入力してください。");
                        var signedIn = await setup.CompleteAsync(challenge, cancellation.Token);
                        return new { signedIn.Login };
                    }
                    finally
                    {
                        Console.CancelKeyPress -= cancel;
                    }
                }
            case "install-url":
                options.RequireCount(0);
                return new { url = setup.InstallationUri?.AbsoluteUri ??
                    throw new InvalidOperationException("GitHub App のインストール先が設定されていません。") };
            case "repositories":
                options.RequireCount(0);
                var listUser = RequireGitHubSignIn(setup);
                return new { listUser.Login, repositories = await setup.ListAsync(listUser, CancellationToken.None) };
            case "select":
                options.RequireCount(1);
                string location = GitHubLocation.NormalizeRepository(options[0]);
                var signedInUser = RequireGitHubSignIn(setup);
                var available = await setup.ListAsync(signedInUser, CancellationToken.None);
                var selected = available.SingleOrDefault(item => item.Location.Equals(location, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("読み書きが許可された非公開リポジトリの一覧にありません。cloud github repositories で確認してください。");
                return CloudSummary(await service.ConnectGitHubAppAsync(selected, signedInUser.AccountId));
            case "create":
                options.RequireCount(0, 1);
                var owner = RequireGitHubSignIn(setup);
                var repository = await setup.CreateAsync(owner, options.Values.Count == 0 ? null : options[0], CancellationToken.None);
                try
                {
                    return CloudSummary(await service.ConnectGitHubAppAsync(repository, owner.AccountId));
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    throw new InvalidOperationException($"{repository.Location} は作成されました。接続できないため、cloud github select で再接続してください。{error.Message}", error);
                }
            default:
                throw new CliUsageException("cloud github のサブコマンドを確認してください。help で一覧を表示できます。");
        }
    }

    private static GitHubSignIn RequireGitHubSignIn(GitHubSetup setup) => setup.LastSignIn()
        ?? throw new InvalidOperationException("先に cloud github login でGitHubにサインインしてください。");

    private async Task<object> ConnectAsync(CliArguments options)
    {
        options.RequireCount(2);
        var backend = options[0] switch
        {
            "github" => CloudBackend.GitHub,
            "onedrive" => CloudBackend.OneDrive,
            "google-drive" => CloudBackend.GoogleDrive,
            _ => throw new CliUsageException("接続先は github、onedrive、google-drive から選んでください。")
        };
        string? token = null;
        string branch = options.Get("branch") ?? "";
        if (backend == CloudBackend.GitHub)
        {
            if (options.Has("token-stdin") && !hasStandardInput)
            {
                throw new CliUsageException("--token-stdin には標準入力からトークンを渡してください。");
            }
            token = options.Has("token-stdin") ? await input.ReadLineAsync() : Environment.GetEnvironmentVariable("IMESYNC_GITHUB_TOKEN");
            if (options.Has("token-stdin") && string.IsNullOrWhiteSpace(token))
            {
                throw new CliUsageException("標準入力にGitHubトークンがありません。");
            }
        }
        else if (options.Has("branch") || options.Has("token-stdin"))
        {
            throw new CliUsageException("--branch と --token-stdin はGitHub接続に指定できます。");
        }
        return CloudSummary(await service.SaveCloudConnectionAsync(backend, options[1], branch, token));
    }

    private async Task<object> OpenToolAsync(string[] args)
    {
        var options = new CliArguments(args);
        options.RequireCount(2);
        if (options[0] != "open")
        {
            throw new CliUsageException("tool open <microsoft|google> と指定してください。");
        }
        var kind = Ime(options[1]);
        await (kind == ImeKind.Microsoft ? service.OpenMicrosoftToolAsync() : service.OpenGoogleToolAsync());
        return new { ime = ImeName(kind), opened = true };
    }

    private static (string Command, string[] Arguments) Subcommand(string[] args) => args.Length > 0
        ? (args[0], args[1..])
        : throw new CliUsageException("サブコマンドを指定してください。help で一覧を表示できます。");

    private static object DictionarySummary(LocalDictionaryState state, ImeKind? kind) => new
    {
        dictionaries = state.Dictionaries.Where(dictionary => kind is null || dictionary.Id.Ime == kind).Select(dictionary => new
        {
            id = Key(dictionary.Id),
            ime = ImeName(dictionary.Id.Ime),
            dictionary.Name,
            wordCount = dictionary.Words.Count,
            dictionary.ExcludedEntryCount,
            localShared = state.LocalSharedDictionaries.Contains(dictionary.Id),
            cloudShared = state.CloudSharedDictionaries.Contains(dictionary.Id),
            localSync = state.LocalProgress.GetValueOrDefault(dictionary.Id),
            cloudSync = state.CloudProgress.GetValueOrDefault(dictionary.Id)
        }).ToArray(),
        links = Links(state),
        state.Messages
    };

    private static object[] Links(LocalDictionaryState state) => state.Links.Select(link => new
    {
        google = Key(link.Google),
        microsoft = Key(link.Microsoft),
        active = state.LocalSharedDictionaries.Contains(link.Google) && state.LocalSharedDictionaries.Contains(link.Microsoft)
    }).ToArray();

    private static object CloudSummary(CloudSettingsView state) => new
    {
        paused = Connection(state.Paused),
        active = Connection(state.Active),
        connections = state.Connections.Select(Connection).ToArray(),
        bindings = state.Bindings.Select(binding => new { dictionary = Key(binding.Dictionary), binding.Name }).ToArray(),
        conflictCount = state.Conflicts.Count,
        state.Messages
    };

    private static object? Connection(CloudConnection? connection) => connection is null ? null : new
    {
        connection.Id,
        backend = connection.Backend switch
        {
            CloudBackend.GitHub => "github",
            CloudBackend.OneDrive => "onedrive",
            _ => "google-drive"
        },
        connection.Location,
        connection.Branch
    };

    private static object[] Conflicts(CloudSettingsView state, bool showWords) => state.Conflicts.Select(conflict => new
    {
        conflict.Channel,
        conflict.WordId,
        choices = conflict.Choices.Select(choice => showWords
            ? (object)new { choice.Operation, deleted = choice.Word is null, choice.Word }
            : new { choice.Operation, deleted = choice.Word is null }).ToArray()
    }).ToArray();

    private static ImeDictionary FindDictionary(LocalDictionaryState state, DictionaryId id) =>
        state.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == id)
        ?? throw new InvalidOperationException("指定した辞書を読み込めません。dictionaries で辞書IDを確認してください。");

    private static DictionaryWord FindWord(ImeDictionary dictionary, string reading, string surface, uint position, string? variant)
    {
        var candidates = dictionary.Words.Where(word => word.Surface == surface &&
            word.PartOfSpeech == position && (variant is null || word.Variant == variant));
        var matches = candidates.Where(word => word.Reading == reading).Take(2).ToArray();
        if (matches.Length == 0)
        {
            string normalized = DictionaryWordFormat.ForWrite(dictionary.Id.Ime, new DictionaryWord(reading, surface, position)).Reading;
            matches = candidates.Where(word => word.Reading == normalized).Take(2).ToArray();
        }
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException("指定した単語が見つかりません。"),
            _ => throw new InvalidOperationException("同じよみ・単語・品詞が複数あります。--match-variant で現在の属性を指定してください。")
        };
    }

    private static DictionaryId Dictionary(string text, ImeKind? expected = null)
    {
        var parts = text.Split(':', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]))
        {
            throw new CliUsageException("dictionaries に表示される辞書IDを指定してください。");
        }
        var kind = Ime(parts[0]);
        if (expected is not null && kind != expected.Value)
        {
            throw new CliUsageException("指定する辞書のIMEを確認してください。");
        }
        return new DictionaryId(kind, parts[1]);
    }

    private static uint Part(string text) => uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint code)
        ? code : throw new CliUsageException("品詞コードには数字を指定してください。parts で一覧を確認できます。");

    private static Guid Id(string text) => Guid.TryParse(text, out var id) && id != Guid.Empty
        ? id : throw new CliUsageException("cloud conflicts に表示される単語IDと版IDを指定してください。");

    private static string Key(DictionaryId id) => $"{ImeName(id.Ime)}:{id.Value}";

    private static string ImeName(ImeKind kind) => kind == ImeKind.Microsoft ? "microsoft" : "google";

    private static ImeKind Ime(string text) => text switch
    {
        "microsoft" => ImeKind.Microsoft,
        "google" => ImeKind.Google,
        _ => throw new CliUsageException("IMEは microsoft または google を指定してください。")
    };
}
