using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace ImeSync;

internal interface ICopyWriteValidator
{
    void ValidateCopyWrites(IReadOnlyList<DictionaryWord> words);
}

internal sealed partial class MicrosoftDictionaryProvider : ICopyWriteValidator
{
    public void ValidateCopyWrites(IReadOnlyList<DictionaryWord> words)
    {
        if (words.Count > 0) MicrosoftCopyCheck.RunAsync(words).GetAwaiter().GetResult();
    }

    internal static void CheckIsolatedCopy(string path, DictionaryWord[] words)
    {
        CreateNativeDictionary(path);
        WithDictionary(path, (dictionary, _) =>
        {
            foreach (var word in words)
            {
                ValidateNewWord(word);
                Register(dictionary, Registration.Head, word);
            }
            return 0;
        });
        var actual = ReadNativeUserDictionary(path).ToHashSet();
        if (words.FirstOrDefault(word => !actual.Contains(word)) is { } mismatch)
            throw new InvalidOperationException($"Microsoft IMEで「{mismatch.Reading} → {mismatch.Surface}」を指定の読み・品詞・コメントで保存できません。コピーを開始する前に中止しました。対象語と品詞を確認してください。");
    }
}

// IFEDictionary can recreate a closed dictionary during a later COM call or at process exit.
// Only the worker accesses the scratch .dic. Its parent removes it after the worker has exited.
internal static class MicrosoftCopyCheck
{
    internal const string WorkerArgument = "--internal-ms-copy-check";
    private const string Prefix = "ImeDicSync-word-copy-";
    private sealed record Reply(bool Checked, string? Error);

    internal static async Task RunAsync(IReadOnlyList<DictionaryWord> words)
    {
        string executable = Environment.ProcessPath ?? throw new IOException("ImeDicSyncの起動元を特定できません。");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        string id = Guid.NewGuid().ToString("N");
        start.ArgumentList.Add(WorkerArgument);
        start.ArgumentList.Add(id);
        string directory = Path.Combine(Path.GetTempPath(), Prefix + id);
        if (Directory.Exists(directory)) throw new IOException("一時辞書の保存先がすでに使われています。");
        Directory.CreateDirectory(directory);
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("コピー前の品詞確認を開始できません。");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try
            {
                var response = JsonSerializer.DeserializeAsync<Reply>(process.StandardOutput.BaseStream,
                    cancellationToken: timeout.Token).AsTask();
                await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, words, cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var reply = await response.ConfigureAwait(false);
                if (process.ExitCode != 0 || reply is not { Checked: true })
                    throw new InvalidOperationException(reply?.Error ?? "コピー前にMicrosoft IMEの保存結果を確認できませんでした。");
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("コピー前のMicrosoft IMEの確認がタイムアウトしました。");
            }
            finally
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit();
                // Microsoft IME can flush its backup after the COM client has already exited.
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        finally
        {
            string path = Path.Combine(directory, "check.dic");
            File.Delete(path);
            File.Delete(path + "_bak");
            Directory.Delete(directory);
        }
    }

    internal static int RunWorker(string[] args)
    {
        Reply reply;
        try
        {
            if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out var id) ||
                !Console.IsInputRedirected || !Console.IsOutputRedirected)
                throw new ArgumentException("無効な辞書確認の呼び出しです。");
            string folder = Path.Combine(Path.GetTempPath(), Prefix + id.ToString("N"));
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                Directory.EnumerateFileSystemEntries(folder).Any())
                throw new IOException("一時辞書に使用できないフォルダーです。");
            var words = JsonSerializer.Deserialize<DictionaryWord[]>(Console.OpenStandardInput())
                ?? throw new InvalidDataException("コピー前確認の対象語がありません。");
            string path = Path.Combine(folder, "check.dic");
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try { MicrosoftDictionaryProvider.CheckIsolatedCopy(path, words); }
                catch (Exception error) when (error is not OutOfMemoryException) { failure = error; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            reply = new(failure is null, failure?.Message);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            reply = new(false, error.Message);
        }
        using var output = Console.OpenStandardOutput();
        JsonSerializer.Serialize(output, reply);
        return reply.Checked ? 0 : 1;
    }
}
