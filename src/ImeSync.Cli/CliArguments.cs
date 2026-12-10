namespace ImeSync;

internal sealed class CliUsageException(string message) : Exception(message);

internal sealed class CliArguments
{
    private readonly Dictionary<string, string?> options = new(StringComparer.Ordinal);

    public List<string> Values { get; } = [];

    public CliArguments(IEnumerable<string> tokens, string[]? valueOptions = null, string[]? flags = null)
    {
        valueOptions ??= [];
        flags ??= [];
        using var source = tokens.GetEnumerator();
        while (source.MoveNext())
        {
            string token = source.Current;
            if (token == "--")
            {
                while (source.MoveNext())
                {
                    Values.Add(source.Current);
                }
                break;
            }
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                Values.Add(token);
                continue;
            }

            var segments = token[2..].Split('=', 2);
            string name = segments[0];
            if (valueOptions.Contains(name))
            {
                if (segments.Length == 1 && (!source.MoveNext() || source.Current.StartsWith("--", StringComparison.Ordinal)))
                {
                    throw new CliUsageException($"--{name} の値を指定してください。");
                }
                AddOption(name, segments.Length == 2 ? segments[1] : source.Current);
            }
            else if (segments.Length == 1 && flags.Contains(name))
            {
                AddOption(name, null);
            }
            else
            {
                throw new CliUsageException("このコマンドで使えないオプションです。help で書式を確認してください。");
            }
        }
    }

    public string this[int index] => Values[index];

    public bool Has(string key) => options.ContainsKey(key);

    public string? Get(string key) => options.GetValueOrDefault(key);

    public void RequireCount(int count) => RequireCount(count, count);

    public void RequireCount(int minimum, int maximum)
    {
        if (Values.Count < minimum || Values.Count > maximum)
        {
            throw new CliUsageException("引数の数を確認してください。help で書式を表示できます。");
        }
    }

    private void AddOption(string name, string? value)
    {
        if (!options.TryAdd(name, value))
        {
            throw new CliUsageException($"--{name} が重複しています。");
        }
    }
}
