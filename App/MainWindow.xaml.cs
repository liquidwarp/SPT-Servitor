using System.ComponentModel;
using System.Reflection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Servitor.Core;

namespace Servitor;

public sealed partial class MainWindow : Window
{
    private readonly WindowFileDrop fileDrop;
    private ArchiveLibrary? library;
    private AuditReport? cachedReport;
    private int auditedArchiveRevision;
    private bool ShowingReport => ModeSelector.SelectedItem == ArchivesMode;
    private DeploymentMode Mode => ModeSelector.SelectedItem == UninstallMode ? DeploymentMode.Uninstall : DeploymentMode.Install;
    private ImportedArchive? reviewArchive;
    private Deployment? review;
    private bool busy;
    private CancellationTokenSource? launchWait;
    private bool deferClose;
    private bool closeRequested;
    private PreviewRow[] installRows = [];
    private PreviewRow[] extraRows = [];
    private bool updatingSelection;
    private ImportBatch? batch;
    private double? archiveReturnOffset;

    private static Visibility WhenEmpty(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    internal static Brush StatusBrush(ArchiveStatus status) => (Brush)Application.Current.Resources[status switch
    {
        ArchiveStatus.Installed => "ArchiveInstalled",
        ArchiveStatus.Uninstalled => "ArchiveUninstalled",
        ArchiveStatus.PartiallyInstalled => "ArchivePartial",
        ArchiveStatus.UnreadableArchive or ArchiveStatus.StatusUnavailable => "ArchiveWarning",
        _ => "ConsoleMuted"
    }];

    private sealed class ImportBatch(int selected, DeploymentMode mode, List<ImportedArchive> archives, List<string> issues)
    {
        public int Selected { get; } = selected;
        public DeploymentMode Mode { get; } = mode;
        public List<ImportedArchive> Archives { get; } = archives;
        public List<string> Issues { get; } = issues;
        public int Applied;
        public int Skipped;
        public int FailedReviews;
        public int Index => Applied + Skipped + FailedReviews;
        public bool HasNext => Index + 1 < Archives.Count;
    }

    public MainWindow()
    {
        InitializeComponent();
        var version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        VersionLabel.Text = "v" + version.Split('+')[0];
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark;
        ModeSelector.SelectedItem = ArchivesMode;
        ModeSelector.SelectionChanged += ChangeMode;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Servitor.ico"));
        fileDrop = new(this, DropArchives);
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated) UpdateCheckModsButton();
        };
        AppWindow.Closing += (_, args) =>
        {
            launchWait?.Cancel();
            if (!deferClose) return;
            args.Cancel = true;
            closeRequested = true;
        };
        var folder = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault()
            ?? Path.GetDirectoryName(Environment.ProcessPath!)!;
        GameLabel.Text = "No folder selected";
        ArchivePath.TextChanging += (_, _) =>
        {
            if (!busy && batch == null && !ShowingReport)
            {
                archiveReturnOffset = null;
                ClearReview("");
            }
            UpdateButtons();
        };
        UpdateButtons();
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var workArea = display.WorkArea;
        int width = Math.Min(1760, workArea.Width), height = Math.Min(1920, workArea.Height);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            workArea.X + (workArea.Width - width) / 2, workArea.Y + (workArea.Height - height) / 2,
            width, height), display);
        try { SevenZip.FindExecutable(); }
        catch (FileNotFoundException error)
        {
            GameLabel.Text = error.Message;
            IdleHint.Text = "7-Zip is required to open the archive workspace.";
            GameButton.IsEnabled = false;
            return;
        }
        if (GamePaths.IsGameFolder(folder)) _ = Run(() => OpenGame(folder));
    }

    private void SizeWorkspace(object sender, SizeChangedEventArgs args)
    {
        // Keep both review lists usable when wrapped notices fill a short window.
        WorkspaceBody.Height = Math.Max(300,
            WorkspaceViewport.ActualHeight - WorkspaceHeader.ActualHeight - WorkspaceLayout.RowSpacing);
    }

    private async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        UpdateButtons();
        Actions.Visibility = Visibility.Collapsed;
        try { await action(); }
        catch (Exception error)
        {
            if (batch == null) await FinishReview(error.Message);
            else
            {
                batch.Issues.Add(error.Message);
                await FinishBatch();
            }
        }
        finally
        {
            busy = false;
            UpdateButtons();
            Actions.Visibility = review == null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (closeRequested) Close();
    }

    private void UpdateButtons()
    {
        IdleHint.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        GameButton.IsEnabled = !busy && batch == null;
        ModeSelector.IsEnabled = GameButton.IsEnabled;
        Files.IsEnabled = Extras.IsEnabled = ToggleCleanup.IsEnabled = !busy;
        ToggleInstall.IsEnabled = !busy && installRows.Any(r => r.CanSelect);
        ArchivePath.IsEnabled = BrowseButton.IsEnabled = GameButton.IsEnabled && library != null;
        LaunchButton.IsEnabled = launchWait != null || BrowseButton.IsEnabled;
        UpdateCheckModsButton();
        RefreshButton.Visibility = ShowingReport ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = ShowingReport && !busy && library != null;
        AuditArchives.IsEnabled = !busy;
        UpdateAuditButtons();
        fileDrop.SetEnabled(BrowseButton.IsEnabled);
        ImportButton.IsEnabled = ArchivePath.IsEnabled && !string.IsNullOrWhiteSpace(ArchivePath.Text);
    }

    private async void ChangeMode(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        UpdateButtons();
        if (busy) return;
        archiveReturnOffset = null;
        if (ShowingReport) await Run(ShowReport);
        else if (reviewArchive is { } archive) await Run(() => ReviewArchive(archive));
        else if (library != null) ClearReview("");
    }

    private void ClearReview(string message)
    {
        reviewArchive = null;
        review = null;
        Actions.Visibility = Visibility.Collapsed;
        Files.ItemsSource = Extras.ItemsSource = null;
        installRows = [];
        extraRows = [];
        ReviewLists.Visibility = Visibility.Collapsed;
        AuditPane.Visibility = Visibility.Collapsed;
        IdlePane.Visibility = Visibility.Visible;
        ArchiveNotice.Visibility = Visibility.Collapsed;
        ServerNotice.IsOpen = false;
        CleanupNotice.IsOpen = false;
        BatchHeading.Visibility = BatchIssues.Visibility = Visibility.Collapsed;
        Output.Text = message;
    }

    private async void ChooseGame(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var folder = await new FolderPicker(AppWindow.Id).PickSingleFolderAsync();
        if (folder == null) return;
        await OpenGame(folder.Path);
    });

    private async Task OpenGame(string folder)
    {
        archiveReturnOffset = null;
        ClearReview("Reading stored archive manifests…");
        var game = Deployment.PrepareGameFolder(folder);
        library = await Task.Run(() => new ArchiveLibrary(game));
        cachedReport = null;
        GameLabel.Text = library.Game;
        IdleHint.Text = "Drop or browse for an archive to review.";
        if (ShowingReport)
        {
            await ShowReport();
            return;
        }
        Output.Text = library.UnreadableArchives.Count == 0 ? "" :
            $"Could not read {string.Join(", ", library.UnreadableArchives)} while loading stored archives.";
    }

    private void UpdateCheckModsButton()
    {
        bool installed = library != null && File.Exists(Path.Combine(library.Game, SptLaunch.CheckModsFileName));
        CheckModsButton.IsEnabled = installed && BrowseButton.IsEnabled;
        string hint = library == null ? "Select an SPT folder to use CheckMods."
            : installed ? "Run CheckMods in the selected SPT folder."
            : $"CheckMods is not installed. Place {SptLaunch.CheckModsFileName} in the selected SPT folder.";
        // The host can still receive pointer events when the button is disabled.
        ToolTipService.SetToolTip(CheckModsHost, hint);
        AutomationProperties.SetHelpText(CheckModsButton, hint);
    }

    private void LaunchCheckMods(object sender, RoutedEventArgs e)
    {
        if (library == null || !CheckModsButton.IsEnabled) return;
        try { SptLaunch.StartCheckMods(library.Game); }
        catch (Exception error)
        {
            Output.Text = $"Could not launch CheckMods. {error.Message}";
            UpdateCheckModsButton();
        }
    }

    private async void LaunchSpt(object sender, RoutedEventArgs e)
    {
        if (launchWait != null)
        {
            launchWait.Cancel();
            return;
        }
        if (library == null || !LaunchButton.IsEnabled) return;
        await Run(async () =>
        {
            using var wait = new CancellationTokenSource();
            launchWait = wait;
            var tooltip = ToolTipService.GetToolTip(LaunchButton);
            LaunchButton.Content = "Cancel wait";
            ToolTipService.SetToolTip(LaunchButton, "Stop waiting and leave the server running.");
            UpdateButtons();
            Output.Text = "Waiting for the SPT server to be ready…";
            try { Output.Text = await SptLaunch.StartAsync(library.Game, wait.Token); }
            catch (OperationCanceledException) when (wait.IsCancellationRequested)
            {
                Output.Text = "Stopped waiting. Servitor did not start the launcher.";
            }
            catch (Exception error) { Output.Text = $"Could not launch SPT. {error.Message}"; }
            finally
            {
                launchWait = null;
                LaunchButton.Content = "Launch SPT";
                ToolTipService.SetToolTip(LaunchButton, tooltip);
            }
        });
    }

    private async void RefreshReport(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        cachedReport = null;
        await ShowReport();
    });

    private void ToggleAllAudit(object sender, RoutedEventArgs e)
    {
        if (AuditArchives.SelectedItems.Count > 0) AuditArchives.SelectedItems.Clear();
        else AuditArchives.SelectAll();
    }

    private void AuditSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAuditButtons();

    private void SelectInstalled(object sender, RoutedEventArgs e) => SelectAuditArchives(a => a.Status == ArchiveStatus.Installed);
    private void SelectUninstalled(object sender, RoutedEventArgs e) => SelectAuditArchives(a => a.Status == ArchiveStatus.Uninstalled);
    private void SelectClientOnly(object sender, RoutedEventArgs e) => SelectAuditArchives(a => a.ClientOnly);
    private void SelectServerOnly(object sender, RoutedEventArgs e) => SelectAuditArchives(a => a.ServerOnly);
    private void SelectBoth(object sender, RoutedEventArgs e) => SelectAuditArchives(a => a.HasBoth);

    private void SelectAuditArchives(Func<StoredArchive, bool> matches)
    {
        AuditArchives.SelectedItems.Clear();
        foreach (StoredArchive archive in AuditArchives.Items)
            if (matches(archive)) AuditArchives.SelectedItems.Add(archive);
    }

    private void UpdateAuditButtons()
    {
        int count = AuditArchives.Items.Count;
        int selected = AuditArchives.SelectedItems.Count;
        ToggleAudit.IsEnabled = AuditSelection.IsEnabled = !busy && count > 0;
        ToggleAudit.Content = selected > 0 ? "Select none" : "Select all";
        AuditExport.IsEnabled = AuditDelete.IsEnabled = AuditInstall.IsEnabled = AuditUninstall.IsEnabled = !busy && selected > 0;
    }

    private string[] SelectedAuditArchives() => AuditArchives.SelectedItems.Cast<StoredArchive>().Select(a => a.Name)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    private async void ReviewAuditArchives(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var paths = SelectedAuditArchives().Select(library!.StoredArchivePath).ToArray();
        var offset = ArchiveScroller()?.VerticalOffset ?? 0;
        ModeSelector.SelectedItem = ReferenceEquals(sender, AuditInstall) ? InstallMode : UninstallMode;
        await ImportArchives(paths, returnOffset: offset);
    });

    private ScrollViewer? ArchiveScroller()
    {
        for (DependencyObject? parent = AuditArchives.ItemsPanelRoot; parent != null && parent != AuditArchives;
             parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollViewer viewer) return viewer;
        return null;
    }

    private async void ExportAuditArchives(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var names = SelectedAuditArchives();
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = "Servitor Mods",
                DefaultFileExtension = ".zip"
            };
            picker.FileTypeChoices.Add("ZIP archive", [".zip"]);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            var destination = file.Path;
            var count = names.Length == 1 ? "1 archive" : $"{names.Length} archives";
            Output.Text = $"Exporting {count}…";
            deferClose = true;
            await Task.Run(() => library!.ExportArchives(names, destination));
            Output.Text = $"Exported {count} to {destination}.";
        }
        catch (Exception error) { Output.Text = $"Could not export archives. {error.Message}"; }
        finally { deferClose = false; }
    });

    private async void DeleteAuditArchives(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var names = SelectedAuditArchives();
        var confirm = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot,
            Title = names.Length == 1 ? "Delete stored archive?" : $"Delete {names.Length} stored archives?",
            Content = new ScrollViewer
            {
                MaxHeight = 280,
                Content = new TextBlock { Text = string.Join(Environment.NewLine, names), TextWrapping = TextWrapping.Wrap }
            },
            PrimaryButtonText = names.Length == 1 ? "Delete archive" : "Delete archives",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        var current = library!;
        var failures = await Task.Run(() =>
        {
            var errors = new List<string>();
            foreach (var name in names)
            {
                try { current.DeleteStoredArchive(name); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{name} — {error.Message}");
                }
            }
            return errors;
        });
        await ShowReport();
        ShowIssues(failures);
    });

    private async Task ShowReport()
    {
        var current = library;
        ClearReview("");
        if (current == null) return;
        var revision = current.ArchiveRevision;
        if (cachedReport == null || auditedArchiveRevision != revision)
        {
            Output.Text = "Loading...";
            var fresh = await Task.Run(current.Audit);
            AuditArchives.ItemsSource = fresh.Archives;
            AuditFindings.ItemsSource = fresh.MissingFiles.Select(path => $"Missing — {path}")
                .Concat(fresh.ModifiedFiles.Select(file => $"Modified — {file.Path} (differs from {file.Archive})"))
                .Concat(fresh.UnmanagedPaths.Select(path => $"Unmanaged — {path}"))
                .Concat(fresh.OrphanedConfigs.Select(path => $"Orphaned — {path}")).ToArray();
            cachedReport = fresh;
            auditedArchiveRevision = revision;
        }
        var report = cachedReport;
        Output.Text = $"{report.ArchivesChecked} {(report.ArchivesChecked == 1 ? "archive" : "archives")} checked" +
            $" · {report.MissingFiles.Count} missing · {report.ModifiedFiles.Count} modified" +
            $" · {report.UnmanagedPaths.Count} unmanaged · {report.OrphanedConfigs.Count} orphaned";
        if (report.UnreadableArchives.Count > 0)
        {
            IssueText.Text = $"Audit incomplete. Could not read {string.Join(", ", report.UnreadableArchives)}.";
            BatchIssues.Visibility = Visibility.Visible;
        }
        ShowIssues(report.Issues);
        EmptyArchives.Visibility = WhenEmpty(AuditArchives.Items.Count);
        EmptyFindings.Visibility = WhenEmpty(AuditFindings.Items.Count);
        IdlePane.Visibility = Visibility.Collapsed;
        AuditPane.Visibility = Visibility.Visible;
    }

    private async void Browse(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(".zip");
        picker.FileTypeFilter.Add(".7z");
        var files = await picker.PickMultipleFilesAsync();
        if (files != null) await ImportArchives(SortedPaths(files.Select(file => file.Path)).ToArray());
    });

    private async void DropArchives(string[] dropped)
    {
        if (!BrowseButton.IsEnabled) return;
        await Run(async () =>
        {
            var paths = new List<string>();
            var issues = new List<string>();
            foreach (var path in SortedPaths(dropped))
            {
                var extension = Path.GetExtension(path);
                if ((extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                     extension.Equals(".7z", StringComparison.OrdinalIgnoreCase)) && !Directory.Exists(path))
                    paths.Add(path);
                else issues.Add($"{Path.GetFileName(path)} — Drop a ZIP or 7z file.");
            }
            await ImportArchives(paths, issues);
        });
    }

    private static IOrderedEnumerable<string> SortedPaths(IEnumerable<string> paths) =>
        paths.OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
             .ThenBy(path => path, StringComparer.OrdinalIgnoreCase);

    private async void Import(object sender, RoutedEventArgs e) =>
        await Run(() => ImportArchives([ArchivePath.Text.Trim().Trim('"')]));

    private async Task<string?> ChooseArchiveName(ArchiveNameSuggestion proposal)
    {
        var (original, suggestion, conflicts) = proposal;
        var message = conflicts.Count > 0 ? $"Servitor detected conflicting versions in {original}."
            : suggestion == original ? $"Servitor couldn't suggest a versioned name for {original}. You can enter one or keep the original name."
            : $"Servitor detected a version in {original}. The original file will stay unchanged.";
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        if (conflicts.Count > 0)
        {
            var lines = conflicts.Select(item =>
                $"{(item.IsServer ? "Server" : "Client")} — {item.Version} ({Path.GetFileName(item.Dll)})");
            content.Children.Add(new ScrollViewer
            {
                MaxHeight = 160,
                Content = new TextBlock
                {
                    Text = string.Join(Environment.NewLine, lines),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            });
            content.Children.Add(new TextBlock
            {
                Text = "Enter a version manually or keep the original name.",
                TextWrapping = TextWrapping.Wrap
            });
        }

        var field = new TextBox { Header = "Stored filename", Text = suggestion };
        AutomationProperties.SetName(field, "Stored filename");
        var error = new TextBlock
        {
            Text = $"Enter a valid Windows filename ending in {Path.GetExtension(original)}.",
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        content.Children.Add(field);
        content.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot,
            Title = "Rename the archive copy?",
            Content = content,
            PrimaryButtonText = "Rename copy",
            CloseButtonText = "Keep original"
        };

        void UpdateName()
        {
            bool changed = field.Text != original;
            bool valid = ArchiveLibrary.IsValidArchiveName(field.Text, original);
            dialog.IsPrimaryButtonEnabled = changed && valid;
            dialog.DefaultButton = changed ? ContentDialogButton.Primary : ContentDialogButton.Close;
            error.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        }

        UpdateName();
        field.TextChanging += (_, _) => UpdateName();
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? field.Text : null;
    }

    private async Task ImportArchives(IReadOnlyList<string> paths, List<string>? dropIssues = null, double? returnOffset = null)
    {
        int total = paths.Count + (dropIssues?.Count ?? 0);
        if (total == 0) return;
        archiveReturnOffset = returnOffset;

        if (total == 1 && !ShowingReport)
        {
            if (paths.Count == 0) { ClearReview(dropIssues![0]); return; }
            ArchivePath.Text = paths[0];
            ClearReview("Importing archive…");
            await ReviewArchive(await library!.ImportAsync(paths[0], ChooseArchiveName));
            return;
        }

        var imported = new List<ImportedArchive>();
        var issues = dropIssues ?? [];
        ArchivePath.Text = ShowingReport && paths.Count == 1 ? paths[0] : "";
        ClearReview("");
        for (int i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            Output.Text = $"Importing {i + 1} of {paths.Count} · {Path.GetFileName(path)}";
            try
            {
                var archive = await library!.ImportAsync(path, ChooseArchiveName);
                imported.Add(archive);
                if (total == 1) ArchivePath.Text = archive.Path;
            }
            catch (Exception error) { issues.Add($"{Path.GetFileName(path)} — Import failed. {error.Message}"); }
        }
        if (ShowingReport)
        {
            await ShowReport();
            var summary = $"{imported.Count} of {total} imported";
            Output.Text = Output.Text.Length == 0 ? summary : $"{summary} · {Output.Text}";
            ShowIssues(issues);
            return;
        }
        batch = new(total, Mode, imported, issues);
        await ReviewNext();
    }

    private async Task ReviewArchive(ImportedArchive archive)
    {
        ClearReview("Comparing files…");
        ArchivePath.Text = archive.Path;
        reviewArchive = archive;
        var mode = Mode;
        ShowReview(await Task.Run(() => archive.Preview(mode)));
    }

    private async Task ReviewNext(bool skipConsecutiveMatches = false)
    {
        var current = batch!;
        while (current.Index < current.Archives.Count)
        {
            var archive = current.Archives[current.Index];
            var name = Path.GetFileName(archive.Path);
            ClearReview("Comparing files…");
            BatchHeading.Text = $"Archive {current.Index + 1} of {current.Archives.Count} · {name}";
            BatchHeading.Visibility = Visibility.Visible;
            try
            {
                var deployment = await Task.Run(() => archive.Preview(current.Mode));
                if (skipConsecutiveMatches && !deployment.HasActions)
                {
                    current.Skipped++;
                    continue;
                }
                ShowReview(deployment);
                return;
            }
            catch (Exception error)
            {
                current.Issues.Add($"{name} — Review failed. {error.Message}");
                current.FailedReviews++;
                skipConsecutiveMatches = false;
            }
        }
        await FinishBatch();
    }

    private async Task FinishBatch()
    {
        var current = batch!;
        batch = null;
        int imported = current.Archives.Count;
        bool uninstall = current.Mode == DeploymentMode.Uninstall;
        var summary = $"{imported} of {current.Selected} archives imported · {current.Applied} {(uninstall ? "uninstalled" : "installed")} · {current.Skipped} skipped";
        if (current.FailedReviews > 0) summary += $" · {current.FailedReviews} failed during review or {(uninstall ? "uninstallation" : "installation")}";
        if (current.Index < imported) summary += $" · {imported - current.Index} left for later";
        await FinishReview(summary);
        ShowIssues(current.Issues);
    }

    private async Task FinishReview(string message)
    {
        if (archiveReturnOffset is not double offset)
        {
            ClearReview(message);
            return;
        }

        archiveReturnOffset = null;
        ModeSelector.SelectedItem = ArchivesMode;
        try
        {
            await ShowReport();
            if (message.Length > 0) Output.Text = message;
            if (offset > 0)
            {
                AuditArchives.UpdateLayout();
                ArchiveScroller()?.ChangeView(null, offset, null, disableAnimation: true);
            }
        }
        catch (Exception error)
        {
            ClearReview(message);
            ShowIssues([$"Could not refresh Archives. {error.Message}"]);
        }
    }

    private void ShowIssues(IReadOnlyList<string> issues)
    {
        if (issues.Count == 0) return;
        var message = string.Join(Environment.NewLine, issues);
        if (BatchIssues.Visibility == Visibility.Visible) message += Environment.NewLine + IssueText.Text;
        IssueText.Text = message;
        BatchIssues.Visibility = Visibility.Visible;
    }

    private void ShowReview(Deployment deployment)
    {
        review = deployment;
        ServerNotice.IsOpen = deployment.SkipServerModsByDefault;
        bool uninstall = review.Mode == DeploymentMode.Uninstall;
        // Optional cleanup can make a review partial even when every archive file matches.
        bool alreadyInstalled = !uninstall && review.Changes.All(c => c.Extra || c.State == FileState.Matching);
        OperationHeading.Text = uninstall ? "Uninstallation" : "Installation";
        AutomationProperties.SetName(Files, uninstall ? "Removal preview" : "Copy preview");
        Output.Text = review.State switch
        {
            _ when uninstall => review.HasActions ? "Review the files to remove." : "All archive files are already absent.",
            _ when alreadyInstalled => "All archive files match the installed files.",
            InstallState.New => "All archive files are new.",
            _ => "Partial overlap with the installation. Review the files below."
        };
        if (!uninstall && review.ArchiveMatches.Count > 0)
        {
            var matches = review.ArchiveMatches.Where(match => !alreadyInstalled || match.SameFiles);
            ArchiveMessage.Text = string.Join(Environment.NewLine, matches.Select(match => match.SameFiles
                ? $"Same files as stored archive {match.Name}."
                : $"Possible update of {match.Name}. Shared files in the two archives — {match.Changed} different, {match.Unchanged} identical."));
            ArchiveNotice.Visibility = ArchiveMessage.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
                ? "Blocking paths are selected with the installation action that replaces them."
                : "Select the extra files and folders to remove.";
            CleanupNotice.IsOpen = true;
        }
        InstallButton.Visibility = review.HasActions ? Visibility.Visible : Visibility.Collapsed;
        SkipMatchingButton.Visibility = !review.HasActions ? Visibility.Visible : Visibility.Collapsed;
        SkipButton.Visibility = review.HasActions && batch != null ? Visibility.Visible : Visibility.Collapsed;
        SkipConsecutiveButton.Content = uninstall ? "Skip consecutive absent archives" : "Skip consecutive matches";
        ToolTipService.SetToolTip(SkipConsecutiveButton, uninstall
            ? "Stop at the next archive with files or extras to remove." : "Stop at the next archive that differs from the installation.");
        SkipConsecutiveButton.Visibility = !review.HasActions && batch is { HasNext: true }
            ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Content = batch == null ? "Cancel" : "Finish review";
        installRows = review.Changes.Where(c => !c.OptionalExtra && c.State != FileState.NewDirectory)
            .OrderBy(c => c.BlockingInstallPath ?? c.Path, StringComparer.OrdinalIgnoreCase)
            .Select(c => new PreviewRow(c, deployment.SelectedByDefault(c))).ToArray();
        extraRows = review.Changes.Where(c => c.OptionalExtra).Select(c => new PreviewRow(c, selected: false)).ToArray();
        foreach (var row in installRows) row.PropertyChanged += InstallSelectionChanged;
        foreach (var row in extraRows) row.PropertyChanged += ExtraChanged;
        Files.ItemsSource = installRows;
        Extras.ItemsSource = extraRows;
        CleanupHeading.Visibility = Extras.Visibility = extraRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CleanupHeight.Height = extraRows.Length > 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        IdlePane.Visibility = Visibility.Collapsed;
        ReviewLists.Visibility = Visibility.Visible;
        UpdateSelectionButtons();
    }

    private void InstallSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (updatingSelection || e.PropertyName != nameof(PreviewRow.Selected) || sender is not PreviewRow row) return;
        var path = row.InstallPath;
        var prefix = path + "/";
        var targets = installRows.Where(other => !other.Change.Extra &&
            (string.Equals(other.Change.Path, path, StringComparison.OrdinalIgnoreCase) ||
             other.Change.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
        SetSelection(targets, row.Selected, updateBlockers: true);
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
        SetSelection(related, remove);
    }

    private bool HasUnselectedInstallRows => installRows.Any(r => r.CanSelect && !r.Selected);
    private void ToggleAllInstall(object sender, RoutedEventArgs e) => SetSelection(installRows, HasUnselectedInstallRows);
    private void ToggleAllCleanup(object sender, RoutedEventArgs e) => SetSelection(extraRows, extraRows.Any(r => !r.Selected));

    private IEnumerable<string> SelectedInstallPaths() =>
        installRows.Where(row => row.Selected && !row.Change.Extra).Select(row => row.Change.Path);

    private void SetSelection(IEnumerable<PreviewRow> rows, bool selected, bool updateBlockers = false)
    {
        updatingSelection = true;
        try
        {
            foreach (var row in rows) row.Selected = selected;
            if (updateBlockers && review!.RequiresCleanup)
            {
                var blockers = review.RequiredBlockers(SelectedInstallPaths());
                foreach (var row in installRows.Where(row => row.Change.RequiredRemoval))
                    row.Selected = blockers.Contains(row.Change.Path);
            }
        }
        finally { updatingSelection = false; }
        UpdateSelectionButtons();
    }

    private void UpdateSelectionButtons()
    {
        ToggleInstall.Content = HasUnselectedInstallRows ? "Select all" : "Deselect all";
        ToggleCleanup.Content = extraRows.All(r => r.Selected) ? "Deselect all" : "Select all";
        string action = review?.Mode == DeploymentMode.Uninstall ? "Uninstall" : "Install";
        InstallButton.Content = installRows.Any(r => r.Selected && r.Change.RequiredRemoval) ? "Install and replace conflicts" :
            batch is { HasNext: true } ? $"{action} & next" : action;
        InstallButton.IsEnabled = extraRows.Any(r => r.Selected) || installRows.Any(r => r.Selected);
    }
    private async void Cancel(object sender, RoutedEventArgs e) =>
        await Run(() => batch == null ? FinishReview("") : FinishBatch());

    private async void Skip(object sender, RoutedEventArgs e) => await SkipCurrent(false);

    private async void SkipConsecutive(object sender, RoutedEventArgs e) => await SkipCurrent(true);

    private Task SkipCurrent(bool skipConsecutiveMatches) => Run(async () =>
    {
        if (batch == null)
        {
            await FinishReview("");
            return;
        }
        batch.Skipped++;
        await ReviewNext(skipConsecutiveMatches);
    });

    private async void Install(object sender, RoutedEventArgs e)
    {
        var deployment = review;
        if (busy || deployment == null) return;
        await Run(InstallCurrent);

        async Task InstallCurrent()
        {
            var selectedInstall = SelectedInstallPaths().ToArray();
            var selectedExtras = extraRows.Where(row => row.Selected).Select(row => row.Change.Path).ToArray();
            bool replaceConflicts = installRows.Any(row => row.Selected && row.Change.RequiredRemoval);
            var name = Path.GetFileName(batch == null ? ArchivePath.Text : batch.Archives[batch.Index].Path);
            bool uninstall = deployment.Mode == DeploymentMode.Uninstall;
            Output.Text = $"{(uninstall ? "Uninstalling" : "Installing")} {name}…";
            deferClose = true;
            cachedReport = null;
            try
            {
                await Task.Run(() => deployment.Apply(selectedInstall, selectedExtras, replaceConflicts));
                if (batch != null) batch.Applied++;
            }
            catch (IncompleteRollbackException error)
            {
                closeRequested = false;
                if (batch == null) await FinishReview("Rollback incomplete.");
                else
                {
                    batch.FailedReviews++;
                    await FinishBatch();
                }
                ShowIssues([$"{name} — {error.Message}"]);
                return;
            }
            catch (Exception error) when (batch != null)
            {
                batch.Issues.Add($"{name} — {(uninstall ? "Uninstallation" : "Installation")} failed. {error.Message}");
                batch.FailedReviews++;
            }
            finally { deferClose = false; }
            if (closeRequested) return;
            if (batch == null) await FinishReview($"{(uninstall ? "Uninstalled" : "Installed")} {name}.");
            else await ReviewNext();
        }
    }
}
