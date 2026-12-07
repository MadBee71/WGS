using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WGS.Games;
using WGS.Services;

namespace WGS.ViewModels;

/// <summary>One row of the community plugin list, with what is installed here.</summary>
public partial class CommunityPluginItem : ObservableObject
{
    public CommunityPluginEntry Entry { get; }
    public CommunityPluginItem(CommunityPluginEntry entry) => Entry = entry;

    public string Title    => Entry.Name;
    public string Subtitle => string.Join(" · ", new[]
    {
        Entry.Game.Length > 0 ? "for " + Entry.Game : "",
        Entry.Author.Length > 0 ? "by " + Entry.Author : "",
        Entry.Version.Length > 0 ? "v" + Entry.Version : "",
    }.Where(s => s.Length > 0));
    public string Description => Entry.Description;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActionText), nameof(CanRemove), nameof(CanAct))]
    private string _installedVersion = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanAct))] private bool _busy;
    [ObservableProperty] private string _status = "";

    public string? Blocked => CommunityPluginService.TooOld(Entry);
    public bool CanRemove  => InstalledVersion.Length > 0;
    public bool UpToDate   => InstalledVersion.Length > 0 && InstalledVersion == Entry.Version;
    public bool CanAct     => !Busy && !UpToDate && Blocked == null;
    public string ActionText => InstalledVersion.Length == 0 ? "Install" : UpToDate ? "Installed ✓" : $"Update (v{InstalledVersion} → v{Entry.Version})";
}

public partial class CommunityPluginsViewModel : BaseViewModel
{
    private readonly CommunityPluginService _service;

    public ObservableCollection<CommunityPluginItem> Items { get; } = [];
    [ObservableProperty] private string _listStatus = "Loading the list...";

    /// <summary>Raised after a plugin was installed, updated or removed — the game lists need refreshing.</summary>
    public event Action? GamesChanged;
    /// <summary>Asks the window to confirm (message) — returns true to go on.</summary>
    public Func<string, bool>? Confirm { get; set; }

    public CommunityPluginsViewModel(CommunityPluginService service) => _service = service;

    [RelayCommand]
    public async Task LoadAsync()
    {
        ListStatus = "Loading the list...";
        Items.Clear();
        try
        {
            var list = await _service.GetListAsync();
            var installed = _service.Installed();
            foreach (var e in list.OrderBy(e => e.Game).ThenBy(e => e.Name))
                Items.Add(new CommunityPluginItem(e) { InstalledVersion = installed.FirstOrDefault(i => i.Id == e.Id)?.Version ?? "" });
            ListStatus = list.Count == 0
                ? "No community plugins are listed yet. Plugins shared on the WGS Discord (#plugins-share) show up here once the WGS owner has checked them."
                : $"{list.Count} plugin{(list.Count == 1 ? "" : "s")} checked by the WGS owner.";
        }
        catch (Exception ex)
        {
            ListStatus = "The list could not be loaded: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task InstallAsync(CommunityPluginItem? item)
    {
        if (item == null || !item.CanAct) return;
        var e = item.Entry;
        if (Confirm != null && !Confirm(
                $"Install {e.Name}{(e.Author.Length > 0 ? " by " + e.Author : "")}?\n\n" +
                "Community plugins are made by WGS users, not by WGS. The WGS owner has checked this one before listing it, " +
                "and the file is verified when it is downloaded — but a plugin is program code that runs with the same rights as WGS. " +
                "Install only plugins you need.")) return;

        item.Busy = true;
        item.Status = "Downloading and checking...";
        try
        {
            var plugin = await _service.InstallAsync(e);
            item.InstalledVersion = e.Version;
            item.Status = $"Installed — pick {plugin.GameName} in Add Server.";
            GamesChanged?.Invoke();
        }
        catch (Exception ex) { item.Status = ex.Message; }
        finally { item.Busy = false; }
    }

    [RelayCommand]
    private void Remove(CommunityPluginItem? item)
    {
        if (item == null || !item.CanRemove) return;
        var gameId = _service.Installed().FirstOrDefault(i => i.Id == item.Entry.Id)?.GameId ?? "";
        var users = ServersUsingGame?.Invoke(gameId) ?? 0;
        if (users > 0)
        {
            item.Status = $"{users} server{(users == 1 ? " uses" : "s use")} this plugin — remove {(users == 1 ? "it" : "them")} first.";
            return;
        }
        if (Confirm != null && !Confirm($"Remove {item.Entry.Name}? The file goes to the Recycle Bin.")) return;
        try
        {
            _service.Remove(item.Entry.Id);
            item.InstalledVersion = "";
            item.Status = "Removed.";
            GamesChanged?.Invoke();
        }
        catch (Exception ex) { item.Status = ex.Message; }
    }

    /// <summary>How many servers use a game id (set by MainViewModel).</summary>
    public Func<string, int>? ServersUsingGame { get; set; }
}
