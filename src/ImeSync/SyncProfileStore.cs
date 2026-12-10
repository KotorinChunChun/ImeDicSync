using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ImeSync;

internal sealed partial class SyncProfileStore(string directory)
{
    private readonly string dbPath = Path.Combine(directory, "local-sync.sqlite3");

    public SyncProfile Read()
    {
        if (!File.Exists(dbPath))
        {
            return SyncProfile.Empty;
        }
        using var database = Open();
        string? payload = null;
        database.Execute("SELECT payload FROM sync_profile WHERE id = 1;", (_, _, values, _) =>
        {
            payload = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values));
            return 0;
        });
        return payload is null
            ? SyncProfile.Empty
            : JsonSerializer.Deserialize<SyncProfile>(payload)
                ?? throw new InvalidDataException("同期設定を読み込めません。");
    }

    public void Write(SyncProfile profile)
    {
        Directory.CreateDirectory(directory);
        using var database = Open();
        string payload = Convert.ToHexString(JsonSerializer.SerializeToUtf8Bytes(profile));
        database.Execute($"INSERT OR REPLACE INTO sync_profile (id, payload) VALUES (1, CAST(X'{payload}' AS TEXT));");
    }

    private Database Open()
    {
        var database = new Database(dbPath);
        try
        {
            database.Execute("PRAGMA synchronous=FULL;");
            database.Execute("CREATE TABLE IF NOT EXISTS sync_profile (id INTEGER PRIMARY KEY, payload TEXT NOT NULL);");
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    private sealed class Database : IDisposable
    {
        private readonly nint handle;

        public Database(string path)
        {
            int result = OpenDatabase(path, out handle, 6, 0);
            if (result != 0)
            {
                Dispose();
                throw new IOException($"同期状態のデータベースを開けませんでした（SQLite {result}）。");
            }
        }

        public void Execute(string sql, RowCallback? callback = null)
        {
            int result = ExecuteSql(handle, sql, callback, 0, out nint error);
            if (error != 0)
            {
                Free(error);
            }
            if (result != 0)
            {
                throw new IOException($"同期状態を保存または読み取りできませんでした（SQLite {result}）。");
            }
        }

        public void Dispose()
        {
            if (handle != 0)
            {
                CloseDatabase(handle);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RowCallback(nint data, int count, nint values, nint names);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenDatabase([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out nint handle, int flags, nint vfs);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ExecuteSql(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        RowCallback? callback, nint data, out nint error);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CloseDatabase(nint handle);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Free(nint pointer);
}
