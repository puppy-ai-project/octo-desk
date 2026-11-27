using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Views;

public partial class FileManagerView : UserControl
{
    public static readonly StyledProperty<IEnumerable<RemoteFileEntry>?> FilesProperty =
        AvaloniaProperty.Register<FileManagerView, IEnumerable<RemoteFileEntry>?>(nameof(Files));

    public static readonly StyledProperty<RemoteFileEntry?> SelectedFileProperty =
        AvaloniaProperty.Register<FileManagerView, RemoteFileEntry?>(nameof(SelectedFile));

    public static readonly StyledProperty<IEnumerable<PathBreadcrumbSegment>?> BreadcrumbsProperty =
        AvaloniaProperty.Register<FileManagerView, IEnumerable<PathBreadcrumbSegment>?>(nameof(Breadcrumbs));

    public static readonly StyledProperty<string> CurrentDirectoryNameProperty =
        AvaloniaProperty.Register<FileManagerView, string>(nameof(CurrentDirectoryName), "/");

    public static readonly StyledProperty<string?> StatusMessageProperty =
        AvaloniaProperty.Register<FileManagerView, string?>(nameof(StatusMessage));

    public static readonly StyledProperty<ICommand?> NavigateCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(NavigateCommand));

    public static readonly StyledProperty<ICommand?> GoHomeCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(GoHomeCommand));

    public static readonly StyledProperty<ICommand?> GoBackCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(GoBackCommand));

    public static readonly StyledProperty<ICommand?> GoForwardCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(GoForwardCommand));

    public static readonly StyledProperty<bool> CanGoBackProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(CanGoBack), false);

    public static readonly StyledProperty<bool> CanGoForwardProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(CanGoForward), false);

    public static readonly StyledProperty<ICommand?> RefreshCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(RefreshCommand));

    public static readonly StyledProperty<ICommand?> OpenEntryCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(OpenEntryCommand));

    public static readonly StyledProperty<bool> IsGridViewProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(IsGridView), false);

    public static readonly StyledProperty<bool> IsListViewProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(IsListView), true);

    public static readonly StyledProperty<bool> ShowHiddenFilesProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(ShowHiddenFiles), true);

    public static readonly StyledProperty<ICommand?> SettingsChangedCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(SettingsChangedCommand));

    public static readonly DirectProperty<FileManagerView, IReadOnlyList<RemoteFileEntry>> DisplayFilesProperty =
        AvaloniaProperty.RegisterDirect<FileManagerView, IReadOnlyList<RemoteFileEntry>>(
            nameof(DisplayFiles),
            o => o.DisplayFiles);

    private IReadOnlyList<RemoteFileEntry> _displayFiles = [];

    public FileManagerView()
    {
        InitializeComponent();
    }

    public IReadOnlyList<RemoteFileEntry> DisplayFiles
    {
        get => _displayFiles;
        private set => SetAndRaise(DisplayFilesProperty, ref _displayFiles, value);
    }

    public IEnumerable<RemoteFileEntry>? Files { get => GetValue(FilesProperty); set => SetValue(FilesProperty, value); }
    public RemoteFileEntry? SelectedFile { get => GetValue(SelectedFileProperty); set => SetValue(SelectedFileProperty, value); }
    public IEnumerable<PathBreadcrumbSegment>? Breadcrumbs { get => GetValue(BreadcrumbsProperty); set => SetValue(BreadcrumbsProperty, value); }
    public string CurrentDirectoryName { get => GetValue(CurrentDirectoryNameProperty); set => SetValue(CurrentDirectoryNameProperty, value); }
    public string? StatusMessage { get => GetValue(StatusMessageProperty); set => SetValue(StatusMessageProperty, value); }
    public ICommand? NavigateCommand { get => GetValue(NavigateCommandProperty); set => SetValue(NavigateCommandProperty, value); }
    public ICommand? GoHomeCommand { get => GetValue(GoHomeCommandProperty); set => SetValue(GoHomeCommandProperty, value); }
    public ICommand? GoBackCommand { get => GetValue(GoBackCommandProperty); set => SetValue(GoBackCommandProperty, value); }
    public ICommand? GoForwardCommand { get => GetValue(GoForwardCommandProperty); set => SetValue(GoForwardCommandProperty, value); }
    public bool CanGoBack { get => GetValue(CanGoBackProperty); set => SetValue(CanGoBackProperty, value); }
    public bool CanGoForward { get => GetValue(CanGoForwardProperty); set => SetValue(CanGoForwardProperty, value); }
    public ICommand? RefreshCommand { get => GetValue(RefreshCommandProperty); set => SetValue(RefreshCommandProperty, value); }
    public ICommand? OpenEntryCommand { get => GetValue(OpenEntryCommandProperty); set => SetValue(OpenEntryCommandProperty, value); }
    public ICommand? SettingsChangedCommand { get => GetValue(SettingsChangedCommandProperty); set => SetValue(SettingsChangedCommandProperty, value); }

    public bool ShowHiddenFiles
    {
        get => GetValue(ShowHiddenFilesProperty);
        set => SetValue(ShowHiddenFilesProperty, value);
    }

    public bool IsGridView
    {
        get => GetValue(IsGridViewProperty);
        set
        {
            SetValue(IsGridViewProperty, value);
            SetValue(IsListViewProperty, !value);
        }
    }

    public bool IsListView
    {
        get => GetValue(IsListViewProperty);
        set
        {
            SetValue(IsListViewProperty, value);
            SetValue(IsGridViewProperty, !value);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FilesProperty || change.Property == ShowHiddenFilesProperty)
        {
            RebuildDisplayFiles();
            if (change.Property == ShowHiddenFilesProperty && ToggleHiddenBtn is not null)
            {
                ToggleHiddenBtn.Opacity = ShowHiddenFiles ? 1.0 : 0.45;
            }
        }
        else if (change.Property == IsGridViewProperty)
        {
            SetValue(IsListViewProperty, !IsGridView);
            SyncViewModeButtons();
        }
    }

    private void SyncViewModeButtons()
    {
        if (ListViewBtn is null || GridViewBtn is null) return;
        ListViewBtn.Classes.Set("active", !IsGridView);
        GridViewBtn.Classes.Set("active", IsGridView);
    }

    private void RebuildDisplayFiles()
    {
        if (Files is null)
        {
            DisplayFiles = [];
            return;
        }

        DisplayFiles = ShowHiddenFiles
            ? Files as IReadOnlyList<RemoteFileEntry> ?? Files.ToArray()
            : Files.Where(item => !item.IsHidden).ToArray();
    }

    private void OnSelectListViewClick(object? sender, RoutedEventArgs e)
    {
        if (!IsGridView) return;
        IsGridView = false;
        NotifySettingsChanged();
    }

    private void OnSelectGridViewClick(object? sender, RoutedEventArgs e)
    {
        if (IsGridView) return;
        IsGridView = true;
        NotifySettingsChanged();
    }

    private void OnToggleHiddenFilesClick(object? sender, RoutedEventArgs e)
    {
        ShowHiddenFiles = !ShowHiddenFiles;
        NotifySettingsChanged();
    }

    private void NotifySettingsChanged()
    {
        if (SettingsChangedCommand?.CanExecute(null) == true)
        {
            SettingsChangedCommand.Execute(null);
        }
    }

    private void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (SelectedFile is not null && OpenEntryCommand?.CanExecute(SelectedFile) == true)
        {
            OpenEntryCommand.Execute(SelectedFile);
        }
    }
}
