using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VidFlow.Localization;
using VidFlow.Models;
using VidFlow.Services;
using Windows.ApplicationModel.DataTransfer;

namespace VidFlow.Pages;

public sealed partial class DownloadsPage : Page
{
    /// <summary>The downloads that pass the filters, kept in step with the full list.</summary>
    readonly ObservableCollection<DownloadItem> _shown = [];
    DownloadFilter _filter = new();

    public DownloadsPage()
    {
        InitializeComponent();
        SettingsPage.AddItems(PlatformCombo, [("", L.Get("Downloads_AllPlatforms")),
            .. PlatformExtensions.Supported.Select(p => (p.ToString(), p.DisplayName()))]);
        PlatformCombo.SelectedIndex = 0;
        SettingsPage.AddItems(KindCombo, ("", L.Get("Downloads_AllKinds")), (nameof(DownloadKind.Video), L.Get("Mode_Video")),
            (nameof(DownloadKind.Audio), L.Get("Mode_Audio")), (nameof(DownloadKind.Gif), L.Get("Mode_Gif")),
            (nameof(DownloadKind.Cover), L.Get("Mode_Cover")),
            (nameof(DownloadKind.Photos), L.Get("Mode_Photos")), (nameof(DownloadKind.Subtitles), L.Get("Mode_Subtitles")));
        KindCombo.SelectedIndex = 0;
        StatusBar.SelectedItem = StatusBar.Items[0];

        DownloadList.ItemsSource = _shown;
        foreach (var item in App.Downloads.Items) item.PropertyChanged += Item_PropertyChanged;
        App.Downloads.Items.CollectionChanged += Items_CollectionChanged;
        Loaded += (_, _) =>
        {
            if (_filter.Status == DownloadStatusFilter.All) StatusBar.SelectedItem = StatusBar.Items[0];
        };
        Refresh();
    }

    void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (DownloadItem item in e.OldItems ?? Array.Empty<DownloadItem>()) item.PropertyChanged -= Item_PropertyChanged;
        foreach (DownloadItem item in e.NewItems ?? Array.Empty<DownloadItem>()) item.PropertyChanged += Item_PropertyChanged;
        // With nothing left the filter bar is hidden, so no filter may stay on; and a new download is never hidden by one.
        if (App.Downloads.Items.Count == 0 || (e.NewItems?.Cast<DownloadItem>().Any(i => !_filter.Matches(i.Record)) ?? false))
            ResetFilters();
        Refresh();
    }

    void ResetFilters()
    {
        _filter = new();
        // Off screen (a download started from another page) its underline wouldn't follow: Loaded sets it instead.
        if (StatusBar.IsLoaded) StatusBar.SelectedItem = StatusBar.Items[0];
        KindCombo.SelectedIndex = 0;
        PlatformCombo.SelectedIndex = 0;
        SearchBox.Text = "";
    }

    /// <summary>A download that finishes or fails moves between status groups (and its title arrives after it is added).</summary>
    void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadItem.State) or nameof(DownloadItem.Title)) Refresh();
    }

    void StatusBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is string tag && Enum.TryParse<DownloadStatusFilter>(tag, out var status))
            SetFilter(_filter with { Status = status });
    }

    void KindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindCombo.SelectedItem is ComboBoxItem { Tag: string tag })
            SetFilter(_filter with { Kind = Enum.TryParse<DownloadKind>(tag, out var kind) ? kind : null });
    }

    void PlatformCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlatformCombo.SelectedItem is ComboBoxItem { Tag: string tag })
            SetFilter(_filter with { Platform = Enum.TryParse<Platform>(tag, out var p) ? p : null });
    }

    void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) =>
        SetFilter(_filter with { Query = sender.Text });

    void SetFilter(DownloadFilter filter)
    {
        if (filter == _filter) return;
        _filter = filter;
        Refresh();
    }

    /// <summary>The list, the counts on the status choices, and the empty state, from the current filters.</summary>
    void Refresh()
    {
        if (StatusBar is null) return;
        var items = App.Downloads.Items;
        DownloadFilter.Sync(_shown, items.Where(i => _filter.Matches(i.Record)).ToList());

        // Counts within the chosen platform and search text, so they say what each choice would show.
        var candidates = items.Where(i => _filter.MatchesExceptStatus(i.Record)).ToList();
        foreach (var choice in StatusBar.Items)
        {
            var status = Enum.Parse<DownloadStatusFilter>((string)choice.Tag);
            var count = status == DownloadStatusFilter.All
                ? candidates.Count
                : candidates.Count(i => DownloadFilter.GroupOf(i.State) == status);
            choice.Text = $"{L.Get($"Downloads_Filter{status}")} {count}";
        }

        var nothing = items.Count == 0;
        FilterBar.Visibility = nothing ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadList.Visibility = _shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyIcon.Glyph = nothing ? "\uE896" : "\uE71C";
        EmptyTitle.Text = L.Get(nothing ? "Downloads_EmptyTitle" : "Downloads_NoMatchTitle");
        EmptyBody.Text = L.Get(nothing ? "Downloads_EmptyBody" : "Downloads_NoMatchBody");
    }

    static DownloadItem ItemOf(object sender) => (DownloadItem)((FrameworkElement)sender).DataContext;

    void Prioritize_Click(object sender, RoutedEventArgs e) => App.Downloads.Prioritize(ItemOf(sender));
    void Pause_Click(object sender, RoutedEventArgs e) => App.Downloads.Pause(ItemOf(sender));
    void Resume_Click(object sender, RoutedEventArgs e) => App.Downloads.Resume(ItemOf(sender));
    void Cancel_Click(object sender, RoutedEventArgs e) => App.Downloads.Cancel(ItemOf(sender));
    void Retry_Click(object sender, RoutedEventArgs e) => App.Downloads.Retry(ItemOf(sender));

    void RetrySubtitles_Click(object sender, RoutedEventArgs e) => App.Downloads.RetrySubtitles(ItemOf(sender));
    void Remove_Click(object sender, RoutedEventArgs e) => App.Downloads.Remove(ItemOf(sender));
    void PauseAll_Click(object sender, RoutedEventArgs e) => App.Downloads.PauseAll();
    void ResumeAll_Click(object sender, RoutedEventArgs e) => App.Downloads.ResumeAll();
    void RetryFailed_Click(object sender, RoutedEventArgs e) => App.Downloads.RetryAllFailed();

    async void ClearFinished_Click(object sender, RoutedEventArgs e)
    {
        var count = App.Downloads.FinishedCount;
        if (count == 0) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Format("Downloads_ClearTitle", count),
            Content = L.Get("Downloads_ClearBody"),
            PrimaryButtonText = L.Get("Downloads_ClearConfirm"),
            CloseButtonText = L.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
        };
        if (await confirm.ShowAsync() == ContentDialogResult.Primary) App.Downloads.ClearFinished();
    }

    void CopyError_Click(object sender, RoutedEventArgs e)
    {
        var item = ItemOf(sender);
        var package = new DataPackage();
        package.SetText($"{item.Title}\n{item.Request.Url}\n\n{item.StatusText}\n\n{item.ErrorDetail}");
        Clipboard.SetContent(package);
    }

    void DownloadRow_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if (ItemOf(sender) is { IsCompleted: true }) OpenFile_Click(sender, new RoutedEventArgs());
    }

    void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var item = ItemOf(sender);
        if (item.FilePath is { } path && File.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        else
            OpenFolder(item.Request.OutputFolder);
    }

    void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = ItemOf(sender);
        if (item.FilePath is { } path && File.Exists(path))
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        else
            OpenFolder(item.Request.OutputFolder);
    }

    void OpenDownloadFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.Current.DownloadFolder);

    static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }
}
