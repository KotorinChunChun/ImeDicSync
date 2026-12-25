using System.Reflection;
using System.Text;
using ImeSync;

namespace ImeDicSync.Extras;

internal static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args is ["help" or "-h" or "--help"])
        {
            Console.WriteLine($"ImeDicSync 付属ツール v{Assembly.GetExecutingAssembly().GetName().Version!.ToString(3)}");
            Console.WriteLine();
            Console.WriteLine(ExtrasCommands.Usage);
            return 0;
        }
        try
        {
            var (cli, command) = TakeCliPath(args);
            new ExtrasCommands(new DictionaryClient(CliProcess.Open(cli)), Console.Out).Execute(command);
            return 0;
        }
        catch (CliUsageException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static (string? Path, string[] Command) TakeCliPath(string[] args)
    {
        int index = Array.IndexOf(args, "--cli");
        if (index < 0) return (null, args);
        if (index + 1 >= args.Length) throw new CliUsageException("--cli の値を指定してください。");
        return (args[index + 1], [.. args[..index], .. args[(index + 2)..]]);
    }
}
