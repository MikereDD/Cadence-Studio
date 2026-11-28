using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CadenceStudio.Core.Models;

namespace CadenceStudio.App;

public partial class PlaylistDestinationDialog : Window
{
    public PlaylistDestinationDialog(
        int trackCount,
        IReadOnlyList<SavedPlaylist> playlists,
        Guid? preferredPlaylistId)
    {
        InitializeComponent();
        DescriptionText.Text = trackCount == 1
            ? "Choose where to add 1 track. The original audio file will not be changed."
            : $"Choose where to add {trackCount:N0} tracks. Original audio files will not be changed.";
        PlaylistList.ItemsSource = playlists;
        PlaylistList.SelectedItem = playlists.FirstOrDefault(
            playlist => playlist.Id == preferredPlaylistId) ?? (playlists.Count > 0 ? playlists[0] : null);
        PlaylistList.SelectionChanged += PlaylistList_SelectionChanged;

        if (playlists.Count > 0)
        {
            ExistingOption.IsChecked = true;
        }
        else
        {
            NewOption.IsChecked = true;
        }

        UpdateChoice();
        Loaded += (_, _) =>
        {
            if (NewOption.IsChecked == true)
            {
                NewNameBox.Focus();
            }
            else
            {
                PlaylistList.Focus();
            }
        };
    }

    public Guid? SelectedPlaylistId { get; private set; }
    public string? NewPlaylistName { get; private set; }

    private void PlaylistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not null)
        {
            ExistingOption.IsChecked = true;
        }
    }

    private void Choice_Changed(object sender, RoutedEventArgs e) => UpdateChoice();

    private void UpdateChoice()
    {
        // Checked events can run while InitializeComponent is still building the window.
        if (PlaylistList is null || NewNamePanel is null || NewNameBox is null ||
            ExistingOption is null || NewOption is null)
        {
            return;
        }

        var useExisting = ExistingOption.IsChecked == true;
        PlaylistList.Visibility = useExisting ? Visibility.Visible : Visibility.Collapsed;
        PlaylistList.IsEnabled = useExisting;
        NewNamePanel.Visibility = useExisting ? Visibility.Collapsed : Visibility.Visible;
        NewNameBox.IsEnabled = !useExisting;
        if (ValidationText is not null)
        {
            ValidationText.Visibility = Visibility.Collapsed;
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (ExistingOption.IsChecked == true)
        {
            if (PlaylistList.SelectedItem is not SavedPlaylist target)
            {
                ShowValidation("Select an existing playlist.");
                return;
            }

            SelectedPlaylistId = target.Id;
            NewPlaylistName = null;
        }
        else
        {
            var name = NewNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                ShowValidation("Enter a name for the new playlist.");
                NewNameBox.Focus();
                return;
            }

            NewPlaylistName = name;
            SelectedPlaylistId = null;
        }

        DialogResult = true;
    }

    private void ShowValidation(string message)
    {
        ValidationText.Text = message;
        ValidationText.Visibility = Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}