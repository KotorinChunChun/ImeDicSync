using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal sealed class SettingsRecoveryStore
{
    private const string Profile = "local-sync.sqlite3";
    private const string Cloud = "cloud-sync.json";
    private const string Catalog = "microsoft-dictionaries.json";
    private const string Marker = "settings-repair.pending";
    private static readonly string[] ActiveFiles = [Profile, Profile + "-wal", Profile + "-shm", Profile + "-journal", Cloud];
    private static readonly JsonSerializerOptions Options = new() { RespectRequiredConstructorParameters = true };
    private readonly string state;
    private readonly string recoveryDirectory;
    private string Generations => Path.Combine(recoveryDirectory, "settings");
    private string Operations => Path.Combine(recoveryDirectory, "operations");

    public SettingsRecoveryStore(string stateDirectory)
    {
        state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
        recoveryDirectory = state + "-recovery";
    }

    public IReadOnlyList<SettingsBackupInfo> List() => All().OrderByDescending(item => item.Generation.CreatedAt)
        .Select(item => Info(item.Id, item.Generation)).ToArray();

    public bool HasAutomatic(string digest)
    {
        var newest = All().Where(item => item.Generation.Automatic).OrderByDescending(item => item.Generation.CreatedAt).FirstOrDefault();
        return newest.Generation is not null && Hash(JsonSerializer.SerializeToUtf8Bytes(newest.Generation.Settings)) == digest;
    }

    public SettingsBackupInfo Save(RecoverySettings settings, bool automatic)
    {
        var generation = new SettingsGeneration(1, DateTimeOffset.UtcNow, automatic, settings);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(generation, Options);
        string id = Hash(bytes);
        Directory.CreateDirectory(Generations);
        AtomicFile.Write(Path.Combine(Generations, id + ".json"), stream => stream.Write(bytes), overwrite: false);
        if (automatic)
        {
            foreach (var old in All().Where(item => item.Generation.Automatic)
                .OrderByDescending(item => item.Generation.CreatedAt).Skip(3))
                File.Delete(Path.Combine(Generations, old.Id + ".json"));
        }
        return Info(id, generation);
    }

    private IEnumerable<(string Id, SettingsGeneration Generation)> All()
    {
        if (!Directory.Exists(Generations)) yield break;
        foreach (var path in Directory.EnumerateFiles(Generations, "*.json"))
        {
            string id = Path.GetFileNameWithoutExtension(path);
            SettingsGeneration generation;
            try { generation = Load(id); }
            catch (Exception error) when (IsUnreadable(error)) { continue; }
            yield return (id, generation);
        }
    }

    public SettingsGeneration Load(string id)
    {
        if (id is not { Length: 64 } || id.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("設定バックアップの世代IDが不正です。");
        byte[] data = File.ReadAllBytes(Path.Combine(Generations, id + ".json"));
        if (Hash(data) != id) throw new InvalidDataException("設定バックアップの内容が変わっています。別の世代を選んでください。");
        var saved = JsonSerializer.Deserialize<SettingsGeneration>(data, Options);
        if (saved is not { Version: 1, Settings.Links: not null, Settings.Managed: not null, Settings.Defaults: not null,
                Settings.Endpoints: not null })
            throw new InvalidDataException("設定バックアップの形式を認識できません。");
        return saved;
    }

    public string Confirmation(string? id)
    {
        if (id is not null) Load(id);
        var material = new StringBuilder().AppendLine(state.ToUpperInvariant()).AppendLine(id ?? "reset");
        foreach (var name in ActiveFiles.Append(Catalog).Append(Marker))
        {
            string path = Path.Combine(state, name);
            material.Append(name).Append('=');
            if (File.Exists(path))
            {
                using var input = File.OpenRead(path);
                material.Append(Convert.ToHexString(SHA256.HashData(input)));
            }
            material.AppendLine();
        }
        return Hash(Encoding.UTF8.GetBytes(material.ToString()));
    }

    public string Install(SyncProfile local, CloudProfile remote, byte[]? repairedCatalog)
    {
        string id = Guid.NewGuid().ToString("N");
        string operation = Path.Combine(Operations, id);
        string archive = Path.Combine(operation, "original");
        string replacement = Path.Combine(operation, "replacement");
        Directory.CreateDirectory(archive);
        Directory.CreateDirectory(replacement);
        foreach (var name in ActiveFiles.Append(Catalog).Append(Marker))
        {
            string source = Path.Combine(state, name);
            if (File.Exists(source)) CopyFlushed(source, Path.Combine(archive, name));
        }
        new SyncProfileStore(replacement).Write(local);
        AtomicFile.Write(Path.Combine(replacement, Cloud), stream => JsonSerializer.Serialize(stream, remote, Options));
        if (repairedCatalog is not null)
            AtomicFile.WriteAllBytes(Path.Combine(replacement, Catalog), repairedCatalog);
        // The staged pair and archive are immutable from this point. A process that starts
        // after an interruption finishes the same replacement before it can synchronize.
        Directory.CreateDirectory(state);
        AtomicFile.WriteAllBytes(Path.Combine(state, Marker), Encoding.ASCII.GetBytes(id));
        FinishInterruptedRepair();
        return archive;
    }

    public bool FinishInterruptedRepair()
    {
        string marker = Path.Combine(state, Marker);
        if (!File.Exists(marker)) return false;
        string id = File.ReadAllText(marker);
        if (!Guid.TryParseExact(id, "N", out var parsed))
            throw new InvalidDataException("自己修復の作業記録が壊れています。設定の初期化または復元を選んでください。");
        string replacement = Path.Combine(Operations, parsed.ToString("N"), "replacement");
        // Open both before touching either live file so missing or inaccessible staging
        // data can never remove the only remaining active profile.
        using var local = File.OpenRead(Path.Combine(replacement, Profile));
        using var remote = File.OpenRead(Path.Combine(replacement, Cloud));
        using var catalog = File.Exists(Path.Combine(replacement, Catalog)) ? File.OpenRead(Path.Combine(replacement, Catalog)) : null;
        foreach (var name in ActiveFiles.Where(name => name != Profile && name != Cloud))
            File.Delete(Path.Combine(state, name));
        AtomicFile.Write(Path.Combine(state, Profile), output => local.CopyTo(output));
        AtomicFile.Write(Path.Combine(state, Cloud), output => remote.CopyTo(output));
        if (catalog is not null) AtomicFile.Write(Path.Combine(state, Catalog), output => catalog.CopyTo(output));
        File.Delete(marker);
        return true;
    }

    private static void CopyFlushed(string source, string destination) =>
        AtomicFile.Write(destination, output => { using var input = File.OpenRead(source); input.CopyTo(output); }, overwrite: false);

    private static SettingsBackupInfo Info(string id, SettingsGeneration saved) => new(id, saved.CreatedAt,
        saved.Settings.Links.Count, saved.Settings.Endpoints.Count, saved.Settings.Endpoints.Sum(endpoint => endpoint.Lanes.Count), saved.Automatic);
    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public static bool IsUnreadable(Exception error) =>
        error is IOException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException or NullReferenceException;
}
