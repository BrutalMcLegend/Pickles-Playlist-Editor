using Microsoft.UI.Xaml;
using Pickles_Playlist_Editor.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Pickles_Playlist_Editor
{
    public sealed partial class MainWindow
    {
        private LivePlaybackController? _livePlayback;
        private readonly DispatcherTimer _livePlaybackUiTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private bool _livePlaybackStartPending;

        private void InitializeLivePlayback()
        {
            _livePlaybackUiTimer.Tick += (_, _) => RefreshLivePlaybackDisplay();
            _livePlaybackUiTimer.Start();
            RefreshLivePlaybackDisplay();
        }

        private async void LivePlayStopButton_Click(object sender, RoutedEventArgs e)
        {
            LivePlaybackController? controller = _livePlayback;
            LivePlaybackSnapshot? snapshot = controller?.Snapshot();
            if (snapshot?.IsPlaying == true || snapshot?.IsTransitioning == true)
            {
                await controller!.StopAsync();
                return;
            }

            if (_livePlaybackStartPending) return;
            _livePlaybackStartPending = true;
            try { await StartLivePlaybackAsync(); }
            finally { _livePlaybackStartPending = false; }
        }

        private async void LivePreviousButton_Click(object sender, RoutedEventArgs e)
        {
            if (_livePlayback != null)
                await _livePlayback.PreviousAsync();
        }

        private async void LiveNextButton_Click(object sender, RoutedEventArgs e)
        {
            if (_livePlayback != null)
                await _livePlayback.NextAsync();
        }

        private async Task StartLivePlaybackAsync()
        {
            List<PlaylistNodeContent> selected = SelectedNodes();
            PlaylistNodeContent? node = selected.FirstOrDefault(n => n.Level == 2)
                ?? selected.FirstOrDefault(n => n.Level == 1);
            PlaylistNodeContent? playlistNode = node?.Level == 2 ? node.Parent : node;
            if (playlistNode == null || !Playlists.TryGetValue(playlistNode.Name, out Playlist? playlist))
            {
                await ShowDialogAsync("Live Playback", "Select a playlist or one of its songs first.");
                return;
            }

            string modPath = Settings.ModName;
            if (string.IsNullOrWhiteSpace(Settings.PenumbraLocation) || string.IsNullOrWhiteSpace(modPath))
            {
                await ShowDialogAsync("Live Playback", "Set the Penumbra mod folder in Settings before starting playback.");
                return;
            }

            Option? off = playlist.Options.FirstOrDefault(o =>
                string.Equals(o.Name, "Off", StringComparison.OrdinalIgnoreCase));
            if (off == null)
            {
                await ShowDialogAsync("Live Playback", "This playlist has no Off entry to use when playback stops.");
                return;
            }

            int requestedIndex = 0;
            if (node?.Level == 2)
            {
                int selectedOption = playlist.Options.FindIndex(o => string.Equals(o.Name, node.Name, StringComparison.Ordinal));
                if (selectedOption >= 0)
                    requestedIndex = playlist.Options.Take(selectedOption)
                        .Count(o => !string.Equals(o.Name, "Off", StringComparison.OrdinalIgnoreCase));
            }

            LiveTrack[] tracks = playlist.Options
                .Where(o => o != null && !string.Equals(o.Name, "Off", StringComparison.OrdinalIgnoreCase))
                .Select(o => new LiveTrack
                {
                    Name = o.Name,
                    ScdPath = Playlist.GetScdPath(o),
                    Duration = BPMDetector.TryGetCachedDuration(Playlist.GetScdPath(o)) ?? TimeSpan.Zero,
                })
                .ToArray();

            if (tracks.Length == 0)
            {
                await ShowDialogAsync("Live Playback", "This playlist contains no songs.");
                return;
            }
            _livePlayback?.Dispose();
            var controller = new LivePlaybackController(
                modPath, modPath, playlist.Name, off.Name, tracks);
            _livePlayback = controller;
            controller.Changed += snapshot =>
            {
                _uiDispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_livePlayback, controller))
                        ApplyLivePlaybackSnapshot(snapshot);
                });
            };

            await controller.StartAsync(Math.Clamp(requestedIndex, 0, tracks.Length - 1));
        }

        private void RefreshLivePlaybackDisplay()
        {
            if (_livePlayback != null)
                ApplyLivePlaybackSnapshot(_livePlayback.Snapshot());
        }

        private void ApplyLivePlaybackSnapshot(LivePlaybackSnapshot snapshot)
        {
            LiveCurrentLabel.Text = snapshot.IsPlaying
                ? snapshot.CurrentSong
                : snapshot.Message.Length > 0 ? snapshot.Message : "Select a playlist or song to begin";
            LiveElapsedLabel.Text = snapshot.IsPlaying
                ? snapshot.Duration > TimeSpan.Zero
                    ? $"{FormatTime(snapshot.Elapsed)} / {FormatTime(snapshot.Duration)}"
                    : FormatTime(snapshot.Elapsed)
                : "0:00";
            LiveUpcomingLabel.Text = string.IsNullOrEmpty(snapshot.UpcomingSong) ? "—" : snapshot.UpcomingSong;
            LiveMessageLabel.Text = snapshot.IsPlaying ? snapshot.Message : string.Empty;
            LivePreviousButton.IsEnabled = snapshot.IsPlaying && snapshot.CanPrevious;
            LiveNextButton.IsEnabled = snapshot.IsPlaying && snapshot.CanNext;
            LivePlayStopIcon.Glyph = snapshot.IsPlaying || snapshot.IsTransitioning ? "\uE71A" : "\uE768";
        }

        private void DisposeLivePlayback()
        {
            _livePlaybackUiTimer.Stop();
            _livePlayback?.Dispose();
            _livePlayback = null;
        }
    }
}
