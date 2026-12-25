namespace ImeSync;

/// <summary>Decides when an estimated reading may be put into the reading field.</summary>
internal sealed class ReadingSuggestion(Func<string, string?> estimate)
{
    /// <summary>True while the reading field holds an estimate that the user has not touched.</summary>
    public bool Active { get; private set; }

    /// <summary>Returns the text for the reading field, or null to leave the field as it is.</summary>
    public string? Next(string surface, string reading)
    {
        if (reading.Length > 0 && !Active) return null;
        var suggested = estimate(surface);
        Active = suggested is not null;
        return (suggested ?? "") == reading ? null : suggested ?? "";
    }

    /// <summary>Call when anything other than <see cref="Next"/> changes the reading field.</summary>
    public void Release() => Active = false;
}
