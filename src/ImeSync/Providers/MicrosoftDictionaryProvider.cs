using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ImeSync;

internal sealed partial class MicrosoftDictionaryProvider : IDictionarySnapshotProvider, IDictionaryLifecycleProvider, IStandaloneDictionaryRemovalProvider,
    IDictionaryProjectionProvider, IMicrosoftDictionaryFiles
{
    private static readonly Guid DictionaryClassId = new("019F7150-E6DB-11D0-83C3-00C04FDDB82E");
    private static readonly Guid DictionaryInterfaceId = typeof(IFEDictionary).GUID;
    private static readonly DictionaryId DefaultId = new(ImeKind.Microsoft, "default");
    private const string RegistryPath = @"Software\Microsoft\IME\15.0\IMEJP\Dictionaries";
    private const uint BufferSize = 65_536;
    private const int MaxPath = 260;
    private const int MoreEntries = 0x00047200;
    private const int EmptyDictionary = 0x00047201;
    private const int WordExists = 0x00047202;
    private const int CommentChanged = 0x00047203;
    private const int NoEntry = unchecked((int)0x80047304);
    private const int InvalidDictionaryFormat = unchecked((int)0x8007000B);
    private const int BinaryUserDictionary = 22;
    private const int MaximumCommentBytes = 256;
    private const int ShiftJisComment = 1;
    private const int UnicodeComment = 2;
    private const uint AllPartsOfSpeech = 0x0001ffff;
    private const uint SelectAll = 0x0f;
    private const uint UserRegistered = 1;

    public ImeKind Kind => ImeKind.Microsoft;

    public IReadOnlyList<ImeDictionary> Read() => ReadSnapshot().Dictionaries;

    public DictionaryReadSnapshot ReadSnapshot() => ReadSnapshot(ReadManagedState());
    internal DictionaryReadSnapshot ReadSnapshotWithCatalog(byte[] bytes) => ReadSnapshot(ParseManagedState(bytes));

    private DictionaryReadSnapshot ReadSnapshot(ManagedState state)
    {
        var dictionaries = new List<ImeDictionary>();
        var failures = new List<DictionaryReadFailure>();
        string? activePath = null;
        ReadDictionary(DefaultId, "ユーザー辞書", () =>
        {
            var current = ReadNativeDefault();
            activePath = current.Path;
            string identity = Identity(current.Path);
            var projected = OwnedWords(state.Projections, identity, current.Words).Values.ToHashSet();
            return new ImeDictionary(DefaultId, "ユーザー辞書", current.Words.Where(word => !projected.Contains(word)).ToArray(), identity);
        });

        foreach (string path in UserDictionaryCandidates(activePath).Where(File.Exists))
        {
            var id = MakeId(path);
            string name = Path.GetFileNameWithoutExtension(path);
            ReadDictionary(id, name, () =>
            {
                RequireReadableFile(path);
                if (!IsUserDictionary(path)) return null;
                var words = WithDictionary(path, (dictionary, _) => ReadWords(dictionary));
                return new ImeDictionary(id, name, words, Identity(path));
            });
        }

        foreach (var dictionary in state.Dictionaries)
        {
            var id = new DictionaryId(Kind, dictionary.Id);
            ReadDictionary(id, dictionary.Name, () =>
            {
                if (dictionary.Native) RequireReadableFile(NativePath(dictionary.Id));
                return new ImeDictionary(id, dictionary.Name, ReadManagedWords(dictionary), dictionary.Id);
            });
        }
        return new DictionaryReadSnapshot(dictionaries, failures);

        void ReadDictionary(DictionaryId id, string name, Func<ImeDictionary?> read)
        {
            try
            {
                if (read() is { } dictionary) dictionaries.Add(dictionary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or COMException)
            {
                failures.Add(new DictionaryReadFailure(id, name, error.Message, error.GetBaseException().HResult));
            }
        }
    }

    private static void RequireReadableFile(string path)
    {
        // GetHeader reports the same format result for an invalid file and some sharing violations.
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            throw new IOException("辞書ファイルが他の処理で使用中です。", error);
        }
    }

    public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() =>
        WithDictionary(null, (dictionary, _) =>
        {
            Require(dictionary.GetPosTable(out nint table, out int count), "品詞一覧の取得");
            if (table == 0 || count is <= 0 or > 4096)
            {
                throw new InvalidDataException("Microsoft IME の品詞一覧の形式が不正です。");
            }

            int size = Marshal.SizeOf<NativePos>();
            var result = new List<PartOfSpeech>(count);
            for (int index = 0; index < count; index++)
            {
                var entry = Marshal.PtrToStructure<NativePos>(table + index * size);
                if (entry.Name == 0)
                {
                    continue;
                }

                string name = ReadAnsi(entry.Name);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(new(entry.Code, name));
                }
            }

            return result.DistinctBy(value => value.Code).ToArray();
        });

    public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
    {
        if (id.Ime != Kind)
        {
            throw new ArgumentException("Microsoft IME の辞書を指定してください。", nameof(id));
        }

        if (changes.Count == 0)
        {
            return;
        }

        if (IsManagedId(id.Value))
        {
            ApplyManaged(id, changes, expectedIdentity);
            return;
        }
        if (id == DefaultId)
        {
            ApplyDefault(changes, expectedIdentity);
            return;
        }
        string? activePath = WithDictionary(null, (_, actualPath) => actualPath);
        string path = KnownUserDictionaries(activePath).SingleOrDefault(item => MakeId(item) == id)
            ?? throw new InvalidOperationException("選択した Microsoft IME のユーザー辞書を開けません。");
        ApplyNative(path, changes, expectedIdentity);
    }

    private static void ApplyNative(string? path, IReadOnlyList<WordChange> changes, string? expectedIdentity)
    {
        var expected = WithDictionary(path, (dictionary, actualPath) =>
        {
            CheckIdentity(actualPath, expectedIdentity);
            var current = ReadWords(dictionary).ToList();
            var pending = new List<(Registration Operation, DictionaryWord Word)>();
            foreach (var change in changes)
            {
                PlanChange(current, pending, change);
            }

            foreach (var (operation, word) in pending)
            {
                Register(dictionary, operation, word);
            }

            return pending.Select(operation => operation.Word)
                .DistinctBy(Key)
                .Select(word => (Key: Key(word), Word: current.SingleOrDefault(item => Key(item) == Key(word))))
                .ToArray();
        });

        var persisted = WithDictionary(path, (dictionary, actualPath) =>
        {
            CheckIdentity(actualPath, expectedIdentity);
            return ReadWords(dictionary);
        });
        foreach (var item in expected)
        {
            var words = persisted.Where(word => Key(word) == item.Key).ToArray();
            if (item.Word is null ? words.Length != 0 : words.Length != 1 || words[0] != item.Word)
            {
                throw new IOException("Microsoft IME の再読込結果が今回の変更と一致しません。");
            }
        }
    }

    private static string Identity(string? path) => path?.ToUpperInvariant() ?? "";

    private static void CheckIdentity(string? path, string? expected)
    {
        if (expected is not null && Identity(path) != expected)
        {
            throw new InvalidOperationException("Microsoft IMEのユーザー辞書が切り替わりました。");
        }
    }

    private static void PlanChange(
        List<DictionaryWord> current,
        List<(Registration, DictionaryWord)> pending,
        WordChange change)
    {
        var before = change.Before;
        var after = change.After is { } requested ? DictionaryWordFormat.ForWrite(ImeKind.Microsoft, requested) : null;
        if (before == after)
        {
            return;
        }

        if (after is not null)
        {
            ValidateNewWord(after);
        }

        var beforeMatches = before is null ? [] : current.Where(word => Key(word) == Key(before)).ToArray();
        var afterMatches = after is null ? [] : current.Where(word => Key(word) == Key(after)).ToArray();
        if (beforeMatches.Length > 1 || afterMatches.Length > 1)
        {
            throw ConcurrentChange();
        }

        var existing = beforeMatches.SingleOrDefault();
        var target = afterMatches.SingleOrDefault();
        bool keepsKey = before is not null && after is not null && Key(before) == Key(after);
        if (keepsKey && existing == after)
        {
            return;
        }
        if (before is not null && existing is not null && existing != before)
        {
            throw ConcurrentChange();
        }
        if (after is not null && target is not null && target != after && !keepsKey)
        {
            throw ConcurrentChange();
        }

        if (before is not null && existing is not null)
        {
            current.Remove(existing);
            if (!keepsKey)
            {
                pending.Add((Registration.Delete, existing));
            }
        }

        if (after is not null && (target is null || keepsKey))
        {
            pending.Add((Registration.Head, after));
            current.Add(after);
        }
    }

    private static InvalidOperationException ConcurrentChange() =>
        new("Microsoft IME の辞書が変更されました。一覧を読み直してから操作してください。");

    private static (string Reading, string Surface, uint PartOfSpeech) Key(DictionaryWord word) =>
        (word.Reading, word.Surface, word.PartOfSpeech);

    private static void ValidateNewWord(DictionaryWord word)
    {
        if (string.IsNullOrWhiteSpace(word.Reading) || string.IsNullOrWhiteSpace(word.Surface) ||
            word.Reading.Any(char.IsControl) || word.Surface.Any(char.IsControl) || word.Comment.Any(char.IsControl))
        {
            throw new ArgumentException("読み、単語、コメントに使用できない文字があります。");
        }

        if (word.Variant.Length != 0)
        {
            throw new ArgumentException("Microsoft IME に登録できない辞書属性があります。");
        }

        if (word.Comment.Length >= MaximumCommentBytes / sizeof(char))
        {
            throw new ArgumentException("Microsoft IME のコメントは127 UTF-16コード単位までです。");
        }
    }

    private static void Register(IFEDictionary dictionary, Registration operation, DictionaryWord word)
    {
        var entry = new NativeWord
        {
            PartOfSpeech = word.PartOfSpeech
        };
        try
        {
            entry.Reading = Marshal.StringToHGlobalUni(word.Reading);
            entry.Surface = Marshal.StringToHGlobalUni(word.Surface);
            if (operation == Registration.Head)
            {
                entry.Comment = Marshal.StringToHGlobalUni(word.Comment);
                entry.CommentType = UnicodeComment;
                entry.CommentSize = (word.Comment.Length + 1) * sizeof(char);
            }

            int status = dictionary.RegisterWord(operation, in entry);
            if (operation == Registration.Head && status is WordExists or CommentChanged)
            {
                return;
            }

            Require(status, operation == Registration.Head ? "単語の登録" : "単語の削除");
        }
        finally
        {
            Marshal.FreeHGlobal(entry.Reading);
            Marshal.FreeHGlobal(entry.Surface);
            Marshal.FreeHGlobal(entry.Comment);
        }
    }

    private static IReadOnlyList<DictionaryWord> ReadWords(IFEDictionary dictionary)
    {
        nint buffer = Marshal.AllocHGlobal((int)BufferSize);
        int entrySize = Marshal.SizeOf<NativeWord>();
        try
        {
            var words = new List<DictionaryWord>();
            int status = dictionary.GetWords(null, null, null, AllPartsOfSpeech, SelectAll, UserRegistered,
                buffer, BufferSize, out uint count);
            while (true)
            {
                if (status == NoEntry && count == 0)
                {
                    return words;
                }
                if (status != MoreEntries)
                {
                    Require(status, "単語の列挙");
                }
                if (count > BufferSize / entrySize || (status == MoreEntries && count == 0))
                {
                    throw new InvalidDataException("Microsoft IME の辞書一覧を最後まで読み取れません。");
                }

                for (int index = 0; index < count; index++)
                {
                    var entry = Marshal.PtrToStructure<NativeWord>(buffer + index * entrySize);
                    var (comment, variant) = ReadComment(entry);
                    string? reading = Marshal.PtrToStringUni(entry.Reading);
                    string? surface = Marshal.PtrToStringUni(entry.Surface);
                    if (reading is null || surface is null)
                    {
                        throw new InvalidDataException("Microsoft IME の辞書に読み取れない単語があります。");
                    }

                    words.Add(new(reading, surface, entry.PartOfSpeech, comment, variant));
                }

                if (status == 0)
                {
                    return words;
                }

                status = dictionary.NextWords(buffer, BufferSize, out count);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (string Comment, string Variant) ReadComment(NativeWord entry)
    {
        if (entry.CommentSize == 0)
        {
            return ("", "");
        }
        if (entry.Comment == 0 || entry.CommentSize < 0 || entry.CommentSize > MaximumCommentBytes)
        {
            throw new InvalidDataException("Microsoft IME の辞書に読み取れないコメントがあります。");
        }

        var bytes = new byte[entry.CommentSize];
        Marshal.Copy(entry.Comment, bytes, 0, bytes.Length);
        return entry.CommentType switch
        {
            ShiftJisComment => (Encoding.GetEncoding(932).GetString(bytes).TrimEnd('\0'), ""),
            UnicodeComment when bytes.Length % 2 == 0 => (Encoding.Unicode.GetString(bytes).TrimEnd('\0'), ""),
            _ => ("", $"ms-comment:{entry.CommentType}:{Convert.ToBase64String(bytes)}")
        };
    }


    private static string UserDictionaryDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "IME", "15.0", "IMEJP", "UserDict");

    private static IReadOnlyList<string> KnownUserDictionaries(string? activePath) =>
        UserDictionaryCandidates(activePath).Where(path => File.Exists(path) && IsUserDictionary(path)).ToArray();

    private static IReadOnlyList<string> UserDictionaryCandidates(string? activePath)
    {
        string userDirectory = UserDictionaryDirectory();
        var registered = RegisteredUserDictionaryPaths(userDirectory).ToArray();
        activePath ??= registered.FirstOrDefault(entry => entry.IsDefault).Path;
        var candidates = registered.Select(entry => entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(userDirectory))
        {
            // The native tool can save a user dictionary without registering it in Windows.
            candidates.UnionWith(Directory.EnumerateFiles(userDirectory, "*.dic"));
        }
        if (activePath is not null)
        {
            candidates.Remove(activePath);
        }
        return candidates.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<(string Path, bool IsDefault)> RegisteredUserDictionaryPaths(string userDirectory)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
        foreach (string name in key?.GetValueNames() ?? [])
        {
            if (!IsDictionaryValue(name) || key?.GetValue(name) is not string value)
            {
                continue;
            }

            string rawPath = value.Trim();
            int suffix = rawPath.LastIndexOf(',');
            if (suffix >= 0 && int.TryParse(rawPath.AsSpan(suffix + 1), out _))
            {
                rawPath = rawPath[..suffix];
            }
            rawPath = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            if (!rawPath.EndsWith(".dic", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string path = Path.GetFullPath(Path.IsPathFullyQualified(rawPath)
                ? rawPath : Path.Combine(userDirectory, rawPath));
            yield return (path, name.Equals("DIC00", StringComparison.OrdinalIgnoreCase));
        }
    }


    private static bool IsDictionaryValue(string name) =>
        name.Length > 3 && name.StartsWith("DIC", StringComparison.OrdinalIgnoreCase) &&
        name.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0;

    private static DictionaryId MakeId(string path) => new(ImeKind.Microsoft, path.ToUpperInvariant());

    private static bool IsUserDictionary(string path)
    {
        nint nativePath = AllocatePath(path);
        try
        {
            return WithObject(dictionary =>
                dictionary.GetHeader(nativePath, 0, out int format, out _) == 0 && format == BinaryUserDictionary);
        }
        finally
        {
            Marshal.FreeHGlobal(nativePath);
        }
    }

    private static T WithDictionary<T>(string? path, Func<IFEDictionary, string?, T> operation)
    {
        nint nativePath = AllocatePath(path);
        try
        {
            return WithObject(dictionary =>
            {
                int status = dictionary.Open(nativePath, 0);
                if (path is null && status == InvalidDictionaryFormat)
                {
                    throw new COMException("Microsoft IMEが辞書を開けません (0x8007000B)。" +
                        "最近追加した辞書がある場合は、Microsoft IMEの辞書設定で形式を確認してください。", status);
                }
                if (status != EmptyDictionary)
                {
                    Require(status, "辞書を開く");
                }

                T result;
                try
                {
                    string? openedPath = path ?? Marshal.PtrToStringAnsi(nativePath);
                    result = operation(dictionary, string.IsNullOrEmpty(openedPath) ? null : openedPath);
                }
                catch
                {
                    dictionary.Close();
                    throw;
                }

                Require(dictionary.Close(), "辞書を閉じる");
                return result;
            });
        }
        finally
        {
            Marshal.FreeHGlobal(nativePath);
        }
    }

    private static nint AllocatePath(string? path)
    {
        if (path is null)
        {
            nint native = Marshal.AllocHGlobal(MaxPath);
            Marshal.Copy(new byte[MaxPath], 0, native, MaxPath);
            return native;
        }

        nint encoded = Marshal.StringToHGlobalAnsi(path);
        try
        {
            int length = 0;
            while (length < MaxPath && Marshal.ReadByte(encoded, length) != 0)
            {
                length++;
            }
            if (length >= MaxPath || Marshal.PtrToStringAnsi(encoded) != path)
            {
                throw new IOException("Microsoft IME の辞書ファイル名を Windows の辞書APIに渡せません。");
            }

            nint native = Marshal.AllocHGlobal(MaxPath);
            var bytes = new byte[MaxPath];
            Marshal.Copy(encoded, bytes, 0, length);
            Marshal.Copy(bytes, 0, native, bytes.Length);
            return native;
        }
        finally
        {
            Marshal.FreeHGlobal(encoded);
        }
    }

    private static T WithObject<T>(Func<IFEDictionary, T> operation)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("Microsoft IME の操作には STA スレッドが必要です。");
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Require(CoCreateInstance(in DictionaryClassId, 0, 1, in DictionaryInterfaceId, out var dictionary),
            "辞書APIを開く");
        try
        {
            return operation(dictionary);
        }
        finally
        {
            Marshal.ReleaseComObject(dictionary);
        }
    }

    private static string ReadAnsi(nint pointer)
    {
        var bytes = new byte[256];
        int size = 0;
        while (size < bytes.Length && (bytes[size] = Marshal.ReadByte(pointer, size)) != 0)
        {
            size++;
        }
        return Encoding.GetEncoding(932).GetString(bytes, 0, size);
    }

    private static void Require(int status, string operation)
    {
        if (status != 0)
        {
            throw new COMException($"Microsoft IME の{operation}に失敗しました (0x{status:X8})。", status);
        }
    }

    private enum Registration
    {
        Head = 0,
        Delete = 2
    }

    // msime.h uses byte packing. IMEWRD is 44 bytes, POSTBL 10 bytes on x64.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct NativeWord
    {
        public nint Reading;
        public nint Surface;
        public uint PartOfSpeech;
        public uint Attributes0;
        public uint Attributes1;
        public int CommentSize;
        public int CommentType;
        public nint Comment;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct NativePos
    {
        public ushort Code;
        public nint Name;
    }

    [ComImport, Guid("019F7153-E6DB-11D0-83C3-00C04FDDB82E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFEDictionary
    {
        [PreserveSig] int Open(nint path, nint header);
        [PreserveSig] int Close();
        [PreserveSig] int GetHeader(nint path, nint header, out int format, out uint type);
        [PreserveSig] int DisplayProperty(nint owner);
        [PreserveSig] int GetPosTable(out nint table, out int count);
        [PreserveSig] int GetWords(
            [MarshalAs(UnmanagedType.LPWStr)] string? first,
            [MarshalAs(UnmanagedType.LPWStr)] string? last,
            [MarshalAs(UnmanagedType.LPWStr)] string? surface,
            uint partOfSpeech, uint select, uint source, nint buffer, uint size, out uint count);
        [PreserveSig] int NextWords(nint buffer, uint size, out uint count);
        [PreserveSig] int Create(nint path, nint header);
        [PreserveSig] int SetHeader(nint header);
        [PreserveSig] int ExistWord(nint word);
        [PreserveSig] int ExistDependency(nint dependency);
        [PreserveSig] int RegisterWord(Registration operation, in NativeWord word);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IFEDictionary dictionary);
}
