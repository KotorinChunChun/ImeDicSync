using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ImeSync;

/// <summary>Fills an empty reading field from the word while the user types the word.</summary>
internal static class ReadingAutoFill
{
    // Long enough to skip the unfinished text that an IME shows during conversion.
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(250);

    public static void Attach(TextBox surface, TextBox reading, Label caption, Func<bool>? enabled = null)
    {
        var suggestion = new ReadingSuggestion(Estimate);
        var timer = new DispatcherTimer { Interval = Delay };
        bool filling = false;

        void Fill()
        {
            if (!timer.IsEnabled) return;
            timer.Stop();
            if (enabled?.Invoke() == false || suggestion.Next(surface.Text, reading.Text) is not { } next) return;
            filling = true;
            reading.Text = next;
            filling = false;
            ShowCaption();
        }

        void ShowCaption() => caption.Content = suggestion.Active ? "よみ（推定）" : "よみ";

        timer.Tick += (_, _) => Fill();
        surface.TextChanged += (_, _) =>
        {
            // Restoring a draft or opening a word for editing also changes the text, but not from the keyboard.
            timer.Stop();
            if (surface.IsKeyboardFocused) timer.Start();
        };
        surface.LostKeyboardFocus += (_, _) => Fill();
        surface.Unloaded += (_, _) => timer.Stop();
        reading.TextChanged += (_, _) =>
        {
            if (filling) return;
            suggestion.Release();
            ShowCaption();
        };
    }

    private static string? Estimate(string surface)
    {
        try
        {
            return JapaneseReading.Estimate(surface);
        }
        catch (COMException)
        {
            // Without Japanese language support the reading is typed by hand as before.
            return null;
        }
    }
}
