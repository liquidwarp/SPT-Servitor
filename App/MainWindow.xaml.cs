using Microsoft.UI.Xaml;
using System.ComponentModel;
using Microsoft.Windows.Storage.Pickers;
using Servitor.Core;

namespace Servitor;

public sealed partial class MainWindow : Window
{
    private ArchiveLibrary? library;
    private Deployment? review;
    private bool busy;
    private PreviewRow[] extraRows = [];
    private bool updatingSelection;

    public MainWindow()
    {
        InitializeComponent();
        var folder = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault()
            ?? Path.GetDirectoryName(Environment.ProcessPath!)!;
        GameLabel.Text = "Choose the SPT folder.";
        ArchivePath.TextChanged += (_, _) =>
        {
            if (!busy) ClearReview("");
            UpdateButtons();
        };
        UpdateButtons();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(880, 1920));
        if (GamePaths.IsGameFolder(folder)) _ = Run(() => OpenGame(folder));
    }

    private async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        UpdateButtons();
        Actions.Visibility = Visibility.Collapsed;
        try { await action(); }
        catch (Exception error) { ClearReview(error.Message); }
        finally
        {
            busy = false;
            UpdateButtons();
            Actions.Visibility = review == null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void UpdateButtons()
    {
        GameButton.IsEnabled = !busy;
        Files.IsEnabled = !busy;
        ArchivePath.IsEnabled = BrowseButton.IsEnabled = !busy && library != null;
        ImportButton.IsEnabled = ArchivePath.IsEnabled && !string.IsNullOrWhiteSpace(ArchivePath.Text);
    }

    private void ClearReview(string message)
    {
        review = null;
        Actions.Visibility = Visibility.Collapsed;
        Files.ItemsSource = null;
        extraRows = [];
        Files.Visibility = Visibility.Collapsed;
        ArchiveNotice.Visibility = Visibility.Collapsed;
        CleanupNotice.IsOpen = false;
        Status.Text = message;
    }

    private async void ChooseGame(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var folder = await new FolderPicker(AppWindow.Id).PickSingleFolderAsync();
        if (folder == null) return;
        await OpenGame(folder.Path);
    });

    private async Task OpenGame(string folder)
    {
        ClearReview("Reading stored archive manifests…");
        var game = Deployment.PrepareGameFolder(folder);
        library = await Task.Run(() => new ArchiveLibrary(game));
        GameLabel.Text = library.Game;
        Status.Text = library.UnreadableArchives.Count == 0 ? "" :
            $"Could not read {string.Join(", ", library.UnreadableArchives)} while loading stored archives.";
    }

    private async void Browse(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(".zip");
        picker.FileTypeFilter.Add(".7z");
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        ArchivePath.Text = file.Path;
        await Compare(file.Path);
    });

    private async void Import(object sender, RoutedEventArgs e) =>
        await Run(() => Compare(ArchivePath.Text.Trim().Trim('"')));

    private async Task Compare(string archive)
    {
        ClearReview("Comparing files…");
        review = await Task.Run(() => library!.Preview(archive));
        Status.Text = review.State switch
        {
            InstallState.Matching => "All archive files match the installed files.",
            InstallState.New => "All archive files are new.",
            _ => "Partial overlap with the installation. Review the files below."
        };
        if (review.ArchiveMatches.Count > 0)
        {
            ArchiveMessage.Text = string.Join(Environment.NewLine, review.ArchiveMatches.Select(match => match.SameFiles
                ? $"Same files as {match.Name}."
                : $"This archive may be an update of {match.Name}. Of the shared files, {match.Changed} changed and {match.Unchanged} stayed the same."));
            ArchiveNotice.Visibility = Visibility.Visible;
        }
        int files = review.Changes.Count(c => c.State == FileState.ExtraFile);
        int folders = review.Changes.Count(c => c.State == FileState.ExtraDirectory);
        if (files + folders > 0)
        {
            var counts = new List<string>();
            if (files > 0) counts.Add(files == 1 ? "1 extra file" : $"{files} extra files");
            if (folders > 0) counts.Add(folders == 1 ? "1 extra folder" : $"{folders} extra folders");
            CleanupNotice.Title = $"Found {string.Join(" and ", counts)}";
            CleanupNotice.Message = review.RequiresCleanup
                ? "Installation removes the blocking paths listed below. Select any other extras you want to remove."
                : "Select the extra files and folders to remove during installation.";
            CleanupNotice.IsOpen = true;
        }
        InstallButton.Content = review.RequiresCleanup ? "Install and replace conflicts" : "Install";
        var rows = review.Changes.OrderByDescending(c => c.RequiredRemoval).ThenByDescending(c => c.Extra)
            .Select(c => new PreviewRow(c)).ToArray();
        extraRows = rows.Where(row => row.Optional).ToArray();
        foreach (var row in extraRows) row.PropertyChanged += ExtraChanged;
        Files.ItemsSource = rows;
        Files.Visibility = Visibility.Visible;
        SelectAll.Visibility = extraRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectionButtons();
    }

    private void ExtraChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (updatingSelection || e.PropertyName != nameof(PreviewRow.Selected) || sender is not PreviewRow row) return;
        var change = row.Change;
        bool remove = row.Selected;
        string prefix = change.Path + "/";
        var related = extraRows.Where(other =>
            (change.State == FileState.ExtraDirectory && other.Change.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
            (!remove && change.Path.StartsWith(other.Change.Path + "/", StringComparison.OrdinalIgnoreCase)));
        SetExtraSelection(related, remove);
    }

    private void SelectAllExtras(object sender, RoutedEventArgs e) => SetExtraSelection(extraRows, true);

    private void SetExtraSelection(IEnumerable<PreviewRow> rows, bool remove)
    {
        updatingSelection = true;
        try
        {
            foreach (var row in rows) row.Selected = remove;
        }
        finally { updatingSelection = false; }
        UpdateSelectionButtons();
    }

    private void UpdateSelectionButtons()
    {
        int selected = extraRows.Count(row => row.Selected);
        SelectAll.IsEnabled = selected < extraRows.Length;
        InstallButton.IsEnabled = selected > 0 || review!.Changes.Any(c => c.RequiredRemoval || (!c.Extra && c.State != FileState.Matching));
    }
    private void Cancel(object sender, RoutedEventArgs e) => ClearReview("");

    private async void Install(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (review == null) return;
        var selectedExtras = extraRows.Where(row => row.Selected).Select(row => row.Change.Path).ToArray();
        var name = Path.GetFileName(ArchivePath.Text.Trim().Trim('"'));
        Status.Text = $"Installing {name}…";
        await Task.Run(() => review.Apply(selectedExtras, replaceConflicts: review.RequiresCleanup));
        ClearReview($"Installed {name}.");
    });
}
