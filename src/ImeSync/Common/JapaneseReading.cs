using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ImeSync;

/// <summary>Estimates how a Japanese word is read with the analyzer built into Windows.</summary>
/// <remarks>
/// Windows.Globalization.JapanesePhoneticAnalyzer is called through its binary interface. The usual projection
/// would add a 25 MB assembly to a distribution of about 1 MB. The analyzer works only on an STA thread.
/// </remarks>
internal static partial class JapaneseReading
{
    private const int MaximumLength = 60;
    private const string AnalyzerClass = "Windows.Globalization.JapanesePhoneticAnalyzer";
    private static readonly Guid AnalyzerStatics = new("88ab9e90-93de-41b2-b4d5-8edb227fd1c2");

    // Slots 0-5 of every WinRT interface belong to IUnknown and IInspectable.
    private const int GetWords = 6, GetAt = 6, GetSize = 7, GetYomiText = 7;

    /// <summary>Returns the reading in hiragana, or null when any part of the word cannot be read.</summary>
    public static string? Estimate(string surface)
    {
        surface = surface.Trim();
        if (surface.Length is 0 or > MaximumLength || !Japanese().IsMatch(surface)) return null;
        string reading = string.Concat(Segments(surface)).Replace('ヴ', 'ゔ');
        return Hiragana().IsMatch(reading) ? reading : null;
    }

    /// <summary>Splits the text into the words that Windows recognizes and returns the reading of each.</summary>
    /// <exception cref="COMException">Japanese language support is missing, or the thread is not STA.</exception>
    public static IReadOnlyList<string> Segments(string text)
    {
        nint name = 0, input = 0, analyzer = 0, words = 0;
        try
        {
            Check(WindowsCreateString(AnalyzerClass, AnalyzerClass.Length, out name));
            Check(RoGetActivationFactory(name, AnalyzerStatics, out analyzer));
            Check(WindowsCreateString(text, text.Length, out input));
            Check(Method<Convert>(analyzer, GetWords)(analyzer, input, out words));
            Check(Method<Count>(words, GetSize)(words, out uint count));
            var result = new string[count];
            for (uint index = 0; index < count; index++)
            {
                nint word = 0, yomi = 0;
                try
                {
                    Check(Method<Item>(words, GetAt)(words, index, out word));
                    Check(Method<Get>(word, GetYomiText)(word, out yomi));
                    result[index] = Marshal.PtrToStringUni(WindowsGetStringRawBuffer(yomi, out uint length), (int)length);
                }
                finally
                {
                    _ = WindowsDeleteString(yomi);
                    Release(word);
                }
            }
            return result;
        }
        finally
        {
            Release(words);
            Release(analyzer);
            _ = WindowsDeleteString(input);
            _ = WindowsDeleteString(name);
        }
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    private static void Release(nint instance)
    {
        if (instance != 0) Marshal.Release(instance);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Convert(nint instance, nint input, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Count(nint instance, out uint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Item(nint instance, uint index, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Get(nint instance, out nint result);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string source, int length, out nint value);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern nint WindowsGetStringRawBuffer(nint value, out uint length);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint className, in Guid interfaceId, out nint factory);

    [GeneratedRegex(@"[ぁ-ゖァ-ヺｦ-ﾟ々\u3400-\u9FFF]")]
    private static partial Regex Japanese();
    [GeneratedRegex(@"^[ぁ-ゖー]+$")]
    private static partial Regex Hiragana();
}
