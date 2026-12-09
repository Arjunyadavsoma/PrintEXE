namespace PrintShopCompanion.App.Services;

using System.Windows;
using System.Windows.Controls;

/// <summary>
/// Minimal page navigation of the v2.0 shell — one content frame, five
/// destinations, code-behind pages (replaces the old reflection-based
/// NavigationService + 13-page catalog).
/// </summary>
public sealed class NavigationService
{
    public const string Link = "link";
    public const string Status = "status";
    public const string Queue = "queue";
    public const string Printers = "printers";
    public const string Settings = "settings";

    private readonly Dictionary<string, Func<UserControl>> _pages = new(StringComparer.Ordinal);
    private Frame? _frame;

    public string Current { get; private set; } = Status;

    public event Action<string>? Navigated;

    public NavigationService()
    {
        _pages[Link] = () => new Views.LinkView();
        _pages[Status] = () => new Views.StatusView();
        _pages[Queue] = () => new Views.QueueView();
        _pages[Printers] = () => new Views.PrintersView();
        _pages[Settings] = () => new Views.SettingsView();
    }

    public void Attach(Frame frame)
    {
        _frame = frame;
        NavigateTo(Current);
    }

    public bool NavigateTo(string destination)
    {
        if (!_pages.TryGetValue(destination, out var factory)) return false;
        if (_frame is null) return false;
        _frame.Content = factory();
        Current = destination;
        Navigated?.Invoke(destination);
        return true;
    }
}
