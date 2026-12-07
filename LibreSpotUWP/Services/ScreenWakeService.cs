using System;
using LibreSpotUWP.Helpers;
using LibreSpotUWP.Interfaces;
using LibreSpotUWP.Models;
using Windows.ApplicationModel.Core;
using Windows.System.Display;
using Windows.UI.Core;

namespace LibreSpotUWP.Services
{
    // Opt-in receiver mode. Windows 10 Mobile withholds the network from the
    // app roughly 1-6 minutes after the screen turns off (Connected Standby),
    // which drops the Spotify session even while PCM is playing. Keeping the
    // display on while local playback is wanted prevents that state. A
    // DisplayRequest only applies while the app is visible: the power button
    // still turns the screen off.
    internal static class ScreenWakeService
    {
        private static readonly object Sync = new object();
        private static DisplayRequest _request;
        private static bool _wanted;
        private static bool _held;
        private static bool _playbackWanted;

        public static void Attach(IMediaService media)
        {
            if (media == null)
                return;
            media.MediaStateChanged += (sender, state) => Update(IsPlaybackWanted(state));
            Update(IsPlaybackWanted(media.Current));
        }

        public static void SettingChanged()
        {
            bool playbackWanted;
            lock (Sync) playbackWanted = _playbackWanted;
            Update(playbackWanted);
        }

        // Loading covers track changes and producer recovery, so the screen
        // does not go dark in the middle of a reconnect.
        private static bool IsPlaybackWanted(MediaState state) =>
            state != null &&
            (state.PlaybackState == LibrespotPlaybackState.Playing ||
             state.PlaybackState == LibrespotPlaybackState.Loading);

        private static void Update(bool playbackWanted)
        {
            bool wanted = playbackWanted && UserSettings.KeepScreenOnWhilePlaying;
            lock (Sync)
            {
                _playbackWanted = playbackWanted;
                if (wanted == _wanted)
                    return;
                _wanted = wanted;
            }

            var dispatcher = CoreApplication.MainView?.CoreWindow?.Dispatcher;
            if (dispatcher == null)
                return;
            _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, Apply);
        }

        private static void Apply()
        {
            bool wanted;
            lock (Sync) wanted = _wanted;
            if (wanted == _held)
                return;

            try
            {
                if (_request == null)
                    _request = new DisplayRequest();
                if (wanted)
                    _request.RequestActive();
                else
                    _request.RequestRelease();
                _held = wanted;
                LogService.Info($"[ScreenWakeService] Screen keep-awake {(wanted ? "held while playback is active" : "released")}.");
            }
            catch (Exception ex)
            {
                LogService.Warn($"[ScreenWakeService] Display request failed: HRESULT=0x{ex.HResult:X8}.");
            }
        }
    }
}
