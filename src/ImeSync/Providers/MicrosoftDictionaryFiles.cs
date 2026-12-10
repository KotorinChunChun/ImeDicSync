using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ImeSync;

internal sealed partial class MicrosoftDictionaryProvider
{
    // Size of the byte-packed IFEDictionary header used by Create (msime.h).
    private const short NativeHeaderSize = 436;

    public string? GetDictionaryPath(DictionaryId id)
    {
        if (id == DefaultId)
        {
            return WithDictionary(null, (_, actual) => actual);
        }
        if (id.Ime != Kind)
        {
            return null;
        }
        if (IsManagedId(id.Value))
        {
            var entry = ReadManagedState().Dictionaries.SingleOrDefault(dictionary => dictionary.Id == id.Value);
            return entry is { Native: true } && File.Exists(NativePath(id.Value)) ? NativePath(id.Value) : null;
        }
        string? active = WithDictionary(null, (_, actual) => actual);
        return KnownUserDictionaries(active).SingleOrDefault(path => MakeId(path) == id);
    }


    public bool CanRemoveStandaloneDictionary(DictionaryId id)
    {
        string? path = StandalonePath(id);
        return path is not null && File.Exists(path) && IsUserDictionary(path) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    }

    public void RemoveStandaloneDictionary(DictionaryId id, Guid operationId)
    {
        string path = StandalonePath(id)
            ?? throw new InvalidOperationException("Windowsに登録済みの辞書や現在のユーザー辞書は削除できません。");
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("削除操作の識別子が正しくありません。", nameof(operationId));
        }
        string saved = $"{path}.imedicsync-removed-{operationId:N}.bak";
        if (!File.Exists(path))
        {
            if (File.Exists(saved))
            {
                return;
            }
            throw new FileNotFoundException("削除する辞書が見つかりません。", path);
        }
        if (File.Exists(saved) || !CanRemoveStandaloneDictionary(id))
        {
            throw new IOException("辞書の状態が変わりました。Windowsに登録された辞書や新しいファイルは保持されます。");
        }
        File.Move(path, saved);
    }

    private static string? StandalonePath(DictionaryId id)
    {
        if (id.Ime != ImeKind.Microsoft || id == DefaultId || IsManagedId(id.Value) ||
            !Path.IsPathFullyQualified(id.Value) || !id.Value.EndsWith(".dic", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string directory = UserDictionaryDirectory();
        string path = Path.GetFullPath(id.Value);
        if (!string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            return null;
        }
        string? active = WithDictionary(null, (_, actual) => actual);
        if (string.IsNullOrEmpty(active) || string.Equals(path, active, StringComparison.OrdinalIgnoreCase) ||
            RegisteredUserDictionaryPaths(directory).Any(entry => string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        // The native IME API can canonicalize the spelling supplied to it.
        return Directory.EnumerateFiles(directory, "*.dic").SingleOrDefault(item =>
            string.Equals(item, path, StringComparison.OrdinalIgnoreCase)) ?? path;
    }


    public DictionaryCopySource ReadDictionaryCopy(string source, DictionaryId? stage = null)
    {
        string input = Path.GetFullPath(source);
        if (!input.EndsWith(".dic", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Microsoft IMEのユーザー辞書（.dic）を指定してください。", nameof(source));
        }
        if (stage is not null)
        {
            RequireManagedId(stage);
        }
        string temp = NewNativeTempPath();
        try
        {
            using (var inputStream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var outputStream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                inputStream.CopyTo(outputStream);
                outputStream.Flush(flushToDisk: true);
            }
            var words = ReadNativeUserDictionary(temp);
            string digest;
            using (var stagedStream = File.OpenRead(temp))
            {
                digest = Convert.ToHexString(SHA256.HashData(stagedStream));
            }
            if (stage is not null)
            {
                File.Move(temp, IncomingPath(stage.Value));
            }
            return new DictionaryCopySource(words, digest);
        }
        finally
        {
            DeleteNativeFiles(temp);
        }
    }

    public void DiscardDictionaryCopy(DictionaryId id)
    {
        RequireManagedId(id);
        DeleteNativeFiles(IncomingPath(id.Value));
    }

    public void EnsureDictionaryCopy(DictionaryId id, string name) => EnsureManagedDictionary(id, name, copy: true);

    private string NativePath(string id) => Path.Combine(managedDirectory, id + ".dic");

    private string IncomingPath(string id) => Path.Combine(managedDirectory, id + ".incoming.dic");

    private string NewNativeTempPath()
    {
        Directory.CreateDirectory(managedDirectory);
        return Path.Combine(managedDirectory, "." + Guid.NewGuid().ToString("N") + ".dic");
    }

    private static void CreateNativeDictionary(string path)
    {
        nint nativePath = AllocatePath(path);
        nint header = Marshal.AllocHGlobal(NativeHeaderSize);
        try
        {
            Marshal.Copy(new byte[NativeHeaderSize], 0, header, NativeHeaderSize);
            Marshal.WriteInt16(header, NativeHeaderSize);
            WithObject(dictionary =>
            {
                Require(dictionary.Create(nativePath, header), "ユーザー辞書ファイルの作成");
                Require(dictionary.Close(), "辞書を閉じる");
                return true;
            });
        }
        finally
        {
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(nativePath);
        }
    }

    private static IReadOnlyList<DictionaryWord> ReadNativeUserDictionary(string path)
    {
        if (!IsUserDictionary(path))
        {
            throw new InvalidDataException("Microsoft IMEのユーザー辞書ファイル（.dic）の形式ではありません。");
        }
        return WithDictionary(path, (dictionary, _) => ReadWords(dictionary));
    }

    private void InstallNativeDictionary(string id, bool copy)
    {
        string path = NativePath(id);
        if (File.Exists(path))
        {
            // A prior attempt can stop after the file is installed, before its management entry is saved.
            ReadNativeUserDictionary(path);
            return;
        }

        if (copy)
        {
            string staged = IncomingPath(id);
            ReadNativeUserDictionary(staged);
            File.Move(staged, path);
            File.Delete(staged + "_bak");
            return;
        }

        string temp = NewNativeTempPath();
        try
        {
            CreateNativeDictionary(temp);
            ReadNativeUserDictionary(temp);
            File.Move(temp, path);
        }
        finally
        {
            DeleteNativeFiles(temp);
        }
    }

    private IReadOnlyList<DictionaryWord> ReadManagedWords(ManagedDictionary entry) =>
        entry.Native ? ReadNativeUserDictionary(NativePath(entry.Id)) : entry.Words;

    private static void DeleteNativeFiles(string path)
    {
        File.Delete(path);
        File.Delete(path + "_bak");
    }
}
