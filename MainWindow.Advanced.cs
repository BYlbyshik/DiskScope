using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskScope;

public partial class MainWindow
{
    private sealed record CleanupFilter(string Label, CleanupKind? Kind = null);
    private sealed record ExtensionBar(string Name, string Size, double Share, Brush Color)
    {
        public string Amount => $"{Size}  ·  {Share:P1}";
    }
    private CleanupCandidate[]? cleanupCandidates;
    private CancellationTokenSource? cleanupSearch;
    private bool advancedMode;

    private void AttachAdvancedView()
    {
        CleanupCategory.ItemsSource = new CleanupFilter[]
        {
            new("Все категории"), new("Временные файлы", CleanupKind.Temporary),
            new("Кэш", CleanupKind.Cache), new("Сборки и зависимости", CleanupKind.Build), new("Журналы", CleanupKind.Logs)
        };
        CleanupCategory.SelectedIndex = 0;
        CleanupList.ContextMenu = CreateFileMenu(() => (CleanupList.SelectedItem as CleanupCandidate)?.Item);
    }

    private void OpenOverview(object sender, RoutedEventArgs e) => SetAdvancedMode(false);

    private async void OpenCleanup(object sender, RoutedEventArgs e)
    {
        SetAdvancedMode(true);
        if (advancedMode)
            await RefreshAdvanced();
    }

    private void SetAdvancedMode(bool enabled)
    {
        advancedMode = enabled;
        OverviewButton.IsChecked = !enabled;
        ModeButton.IsChecked = enabled;
        StandardView.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        AdvancedView.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearAdvanced()
    {
        cleanupSearch?.Cancel();
        cleanupSearch = null;
        cleanupCandidates = null;
        CleanupList.ItemsSource = null;
        ExtensionChart.ItemsSource = null;
        AdvancedAverage.Text = AdvancedTypes.Text = AdvancedSkipped.Text = "—";
        CleanupSummary.Text = "";
        CleanupEmpty.Text = "Сначала отсканируйте диск или папку";
        CleanupEmpty.Visibility = Visibility.Visible;
        UpdateCleanupSelection();
    }

    private async Task RefreshAdvanced()
    {
        if (!advancedMode || closing || result is not { } snapshot)
            return;

        AdvancedAverage.Text = snapshot.Progress.Files > 0
            ? ByteSize.Format(snapshot.Progress.Bytes / snapshot.Progress.Files) : "—";
        AdvancedTypes.Text = snapshot.Groups.Length.ToString("N0");
        AdvancedSkipped.Text = (snapshot.SkippedDirectories + snapshot.SkippedLinks + snapshot.SkippedMounts).ToString("N0");
        ExtensionChart.ItemsSource = snapshot.Groups.Take(8)
            .Select((group, rank) => new ExtensionBar(group.Name, group.SizeText,
                snapshot.Progress.Bytes > 0 ? group.Size / (double)snapshot.Progress.Bytes : 0,
                TreemapView.StatisticsAccent(rank))).ToArray();

        if (cleanupCandidates is null)
        {
            if (cleanupSearch is not null)
                return;
            using var search = new CancellationTokenSource();
            cleanupSearch = search;
            CleanupEmpty.Text = "Ищем кандидатов в результатах сканирования…";
            CleanupEmpty.Visibility = Visibility.Visible;
            try
            {
                CleanupCandidate[] found = await Task.Run(() => CleanupAnalysis.Find(snapshot.Root, search.Token));
                if (closing || search.IsCancellationRequested || cleanupSearch != search)
                    return;
                cleanupCandidates = found;
            }
            catch (OperationCanceledException) when (search.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                if (cleanupSearch == search)
                    cleanupSearch = null;
            }
        }

        ShowCleanupCandidates();
    }

    private void ShowCleanupCandidates()
    {
        if (cleanupCandidates is not { } all)
            return;
        CleanupKind? kind = (CleanupCategory.SelectedItem as CleanupFilter)?.Kind;
        CleanupCandidate[] visible = kind is null ? all : all.Where(candidate => candidate.Kind == kind).ToArray();
        CleanupList.ItemsSource = visible;
        CleanupEmpty.Text = "В этой категории кандидатов нет";
        CleanupEmpty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CleanupSummary.Text = $"{visible.Length:N0} элементов · {ByteSize.Format(visible.Sum(candidate => candidate.Item.Size))}";
        UpdateCleanupSelection();
    }

    private void CleanupCategoryChanged(object sender, SelectionChangedEventArgs e) => ShowCleanupCandidates();
    private void CleanupSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCleanupSelection();

    private void UpdateCleanupSelection()
    {
        if (!ready)
            return;
        int selection = CleanupList.SelectedItems.Count;
        bool available = selection > 0 && !fileActionInProgress && scanCancellation is null;
        AdvancedReveal.IsEnabled = available && selection == 1;
        AdvancedDelete.IsEnabled = available;
        AdvancedTrash.IsEnabled = available && targetPath is { } target && CanRecycleTarget(target);
        long selectedBytes = CleanupList.SelectedItems.Cast<CleanupCandidate>().Sum(candidate => candidate.Item.Size);
        CleanupSelection.Text = selection == 0 ? "Выберите элементы" :
            $"{selection:N0} выбрано · {ByteSize.Format(selectedBytes)}";
    }

    private async void CleanupGoTo(object sender, RoutedEventArgs e)
    {
        if (CleanupList.SelectedItem is CleanupCandidate candidate)
            await ShowItemInResults(candidate.Item);
    }

    private async void CleanupDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(CleanupList, source) is ListBoxItem { DataContext: CleanupCandidate candidate })
            await ShowItemInResults(candidate.Item);
    }

    private void SelectCleanupContextRow(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(CleanupList, source) is ListBoxItem { DataContext: CleanupCandidate candidate })
            CleanupList.SelectedItem = candidate;
        else
            CleanupList.UnselectAll();
    }

    private async void CleanupTrash(object sender, RoutedEventArgs e) => await RemoveCleanupSelection(false);
    private async void CleanupDelete(object sender, RoutedEventArgs e) => await RemoveCleanupSelection(true);

    private Task RemoveCleanupSelection(bool permanently) =>
        RemoveItems(CleanupList.SelectedItems.Cast<CleanupCandidate>().Select(candidate => candidate.Item).ToArray(), permanently);
}
