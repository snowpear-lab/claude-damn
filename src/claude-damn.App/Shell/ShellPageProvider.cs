namespace ClaudeDamn.App.Shell;

/// <summary>Creates each page the first time it is shown and keeps it, so page state survives switching.</summary>
internal sealed class ShellPageProvider(IReadOnlyDictionary<string, Func<object>> factories)
{
    private readonly Dictionary<string, object> _pages = new();

    public object Get(string key)
    {
        if (!_pages.TryGetValue(key, out var page)) _pages[key] = page = factories[key]();
        return page;
    }
}
