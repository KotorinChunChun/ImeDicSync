using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace ImeProbe;

internal static class MicrosoftDictionary
{
    // MSIME.Japan.FEDict.15 and IFEDictionary on Windows 11.
    private static readonly Guid DictionaryClassId = new("019F7150-E6DB-11D0-83C3-00C04FDDB82E");
    private static readonly Guid DictionaryInterfaceId = typeof(IFEDictionary).GUID;
    private const uint InProcessServer = 1;
    private const int Success = 0;
    private const int MoreEntries = 0x00047200;
    private const int EmptyDictionary = 0x00047201;
    private const int WordExists = 0x00047202;
    private const int NoEntry = unchecked((int)0x80047304);
    private const uint AllPartsOfSpeech = 0x0001ffff;
    private const uint SelectReadingDisplayAndPartOfSpeech = 0x00000007;
    private const uint UserRegistered = 1;
    private const ushort CommonNoun = 100;
    private const uint BufferSize = 65_536;

    public static int Run(string[] args)
    {
        if (args.Length != 4 || args[1] is not ("contains" or "add" or "delete") ||
            string.IsNullOrWhiteSpace(args[2]) || string.IsNullOrWhiteSpace(args[3]) ||
            args[2].IndexOfAny(['\0', '*']) >= 0 || args[3].IndexOfAny(['\0', '*']) >= 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { outcome = "invalid_arguments" }));
            return 2;
        }

        // The in-process Japanese IME object is registered ThreadingModel=Apartment.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return Execute(args[1], args[2], args[3]);
        }

        int exitCode = 1;
        var thread = new Thread(() => exitCode = Execute(args[1], args[2], args[3]));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static int Execute(string command, string reading, string word)
    {
        try
        {
            bool wasPresent = WithDictionary(dictionary => Contains(dictionary, reading, word));
            bool shouldBePresent = command == "add";
            if (command == "contains" || wasPresent == shouldBePresent)
            {
                string outcome = command == "contains" ? "checked" :
                    wasPresent ? "already_present" : "already_absent";
                return Report(outcome, wasPresent);
            }

            WithDictionary(dictionary =>
            {
                var entry = new ImeWord { Reading = reading, Display = word, PartOfSpeech = CommonNoun };
                int hr = dictionary.RegisterWord(shouldBePresent ? Registration.Head : Registration.Delete, ref entry);
                if (shouldBePresent && hr == WordExists)
                {
                    return hr;
                }

                Require(hr, "RegisterWord");
                return hr;
            });

            // Close and reopen before checking persistence. The CLI can also check in a fresh process.
            bool isPresent = WithDictionary(dictionary => Contains(dictionary, reading, word));
            if (isPresent != shouldBePresent)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { outcome = "verification_failed", contains = isPresent }));
                return 1;
            }

            return Report(shouldBePresent ? "added" : "deleted", isPresent);
        }
        catch (COMException exception)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                outcome = "ime_error",
                stage = exception.Message,
                hresult = $"0x{exception.HResult:X8}"
            }));
            return 1;
        }
    }

    private static int Report(string outcome, bool contains)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { outcome, contains }));
        return 0;
    }

    private static T WithDictionary<T>(Func<IFEDictionary, T> callback)
    {
        int hr = CoCreateInstance(in DictionaryClassId, 0, InProcessServer, in DictionaryInterfaceId, out var dictionary);
        Require(hr, "CoCreateInstance");

        try
        {
            hr = dictionary.Open(0, 0);
            if (hr != EmptyDictionary)
            {
                Require(hr, "Open");
            }

            T value;
            try
            {
                value = callback(dictionary);
            }
            catch
            {
                dictionary.Close();
                throw;
            }

            Require(dictionary.Close(), "Close");
            return value;
        }
        finally
        {
            Marshal.ReleaseComObject(dictionary);
        }
    }

    private static bool Contains(IFEDictionary dictionary, string reading, string word)
    {
        nint buffer = Marshal.AllocHGlobal(checked((int)BufferSize));
        try
        {
            int hr = dictionary.GetWords(reading, reading, word, AllPartsOfSpeech,
                SelectReadingDisplayAndPartOfSpeech, UserRegistered, buffer, BufferSize, out uint count);
            string method = "GetWords";
            int entrySize = Marshal.SizeOf<NativeImeWord>();
            bool contains = false;

            while (true)
            {
                if (hr == NoEntry && count == 0)
                {
                    return contains;
                }

                if (hr != MoreEntries)
                {
                    Require(hr, method);
                }

                if (count > BufferSize / entrySize || (hr == MoreEntries && count == 0))
                {
                    throw new COMException(method, unchecked((int)0x8007000D));
                }

                for (int index = 0; index < count; index++)
                {
                    var entry = Marshal.PtrToStructure<NativeImeWord>(buffer + index * entrySize);
                    if ((ushort)entry.PartOfSpeech == CommonNoun &&
                        string.Equals(Marshal.PtrToStringUni(entry.Reading), reading, StringComparison.Ordinal) &&
                        string.Equals(Marshal.PtrToStringUni(entry.Display), word, StringComparison.Ordinal))
                    {
                        contains = true;
                    }
                }

                if (hr == Success)
                {
                    return contains;
                }

                method = "NextWords";
                hr = dictionary.NextWords(buffer, BufferSize, out count);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void Require(int hr, string method)
    {
        if (hr != Success)
        {
            throw new COMException(method, hr);
        }
    }

    private enum Registration
    {
        Head = 0,
        Delete = 2
    }

    // msime.h uses #pragma pack(1). IMEWRD occupies 44 bytes on x64.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct NativeImeWord
    {
        public nint Reading;
        public nint Display;
        public uint PartOfSpeech;
        public uint Attributes0;
        public uint Attributes1;
        public int CommentSize;
        public int CommentType;
        public nint Comment;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ImeWord
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Reading;
        [MarshalAs(UnmanagedType.LPWStr)] public string Display;
        public uint PartOfSpeech;
        public uint Attributes0;
        public uint Attributes1;
        public int CommentSize;
        public int CommentType;
        public nint Comment;
    }

    [ComImport]
    [Guid("019F7153-E6DB-11D0-83C3-00C04FDDB82E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFEDictionary
    {
        [PreserveSig] int Open(nint dictionaryPath, nint header);
        [PreserveSig] int Close();
        [PreserveSig] int GetHeader(nint dictionaryPath, nint header, nint format, nint type);
        [PreserveSig] int DisplayProperty(nint owner);
        [PreserveSig] int GetPosTable(out nint table, out int count);
        [PreserveSig] int GetWords(
            [MarshalAs(UnmanagedType.LPWStr)] string first,
            [MarshalAs(UnmanagedType.LPWStr)] string last,
            [MarshalAs(UnmanagedType.LPWStr)] string display,
            uint partOfSpeech, uint select, uint source, nint buffer, uint size, out uint count);
        [PreserveSig] int NextWords(nint buffer, uint size, out uint count);
        [PreserveSig] int Create(nint dictionaryPath, nint header);
        [PreserveSig] int SetHeader(nint header);
        [PreserveSig] int ExistWord(nint word);
        [PreserveSig] int ExistDependency(nint dependency);
        [PreserveSig] int RegisterWord(Registration operation, [In] ref ImeWord word);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid classId, nint outer, uint context, in Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IFEDictionary dictionary);
}
