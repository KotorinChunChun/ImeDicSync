using System.Text;
using System.Text.Json;

namespace ImeProbe;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            return args.FirstOrDefault() switch
            {
                "microsoft" => MicrosoftDictionary.Run(args),
                "candidate" when args.Length == 6 => CandidateProbe.Run(args),
                _ => throw new ArgumentException(
                    "microsoft contains|add|delete <よみ> <単語> / candidate google|microsoft <romaji> <よみ> <単語> <結果JSON>")
            };
        }
        catch (Exception error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { error = error.Message, hresult = $"0x{error.HResult:X8}" }));
            return 1;
        }
    }
}
