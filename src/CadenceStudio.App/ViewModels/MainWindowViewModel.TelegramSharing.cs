using CadenceStudio.App.Mvvm;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Models;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private void InitializeTelegramSharingCommands()
    {
        ShareTrackToTelegramCommand =
            new RelayCommand<Track>(ShareTrackToTelegram);

        ShareCurrentTrackToTelegramCommand =
            new RelayCommand(
                () =>
                {
                    if (!IsLocalPlaybackSource)
                        return;

                    ShareTrackToTelegram(CurrentTrack);
                },
                () => IsLocalPlaybackSource);
    }

    private void ShareTrackToTelegram(Track? track)
    {
        var result = TelegramDesktopShareService.Open(track);
        StatusText = result.Message;
    }
}