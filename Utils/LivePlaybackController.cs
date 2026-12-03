using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pickles_Playlist_Editor.Utils
{
    /// <summary>One song in the immutable order captured when Live Playback starts.</summary>
    internal sealed class LiveTrack
    {
        public string Name { get; init; } = string.Empty;
        public string ScdPath { get; init; } = string.Empty;
        public TimeSpan Duration { get; set; }
    }

    internal sealed class LivePlaybackSnapshot
    {
        public bool IsPlaying { get; init; }
        public bool IsTransitioning { get; init; }
        public string CurrentSong { get; init; } = string.Empty;
        public string UpcomingSong { get; init; } = string.Empty;
        public TimeSpan Elapsed { get; init; }
        public TimeSpan Duration { get; init; }
        public string Message { get; init; } = string.Empty;
        public bool CanPrevious { get; init; }
        public bool CanNext { get; init; }
    }

    /// <summary>
    /// Penumbra selection/redraw scheduling for the live player. It owns no UI objects and never
    /// polls Penumbra; the window only asks for snapshots to refresh the elapsed-time display.
    /// </summary>
    internal sealed class LivePlaybackController : IDisposable
    {
        private static readonly TimeSpan FirstSongPreparation = TimeSpan.FromMilliseconds(1500);
        private static readonly TimeSpan QueueLead = TimeSpan.FromSeconds(10);

        private readonly SemaphoreSlim _transitionGate = new(1, 1);
        private readonly object _sync = new();
        private readonly string _modPath;
        private readonly string _modName;
        private readonly string _playlistName;
        private readonly string _offName;
        private readonly IReadOnlyList<LiveTrack> _tracks;
        private readonly Stopwatch _stopwatch = new();
        private CancellationTokenSource? _runCts;
        private int _generation;
        private int _currentIndex = -1;
        private int _preparedIndex = -1;
        private string _message = string.Empty;
        private bool _isTransitioning;
        private bool _disposed;

        public event Action<LivePlaybackSnapshot>? Changed;

        public LivePlaybackController(string modPath, string modName, string playlistName,
            string offName, IReadOnlyList<LiveTrack> tracks)
        {
            _modPath = modPath;
            _modName = modName;
            _playlistName = playlistName;
            _offName = offName;
            _tracks = tracks;
        }

        public LivePlaybackSnapshot Snapshot()
        {
            lock (_sync)
            {
                int index = _currentIndex;
                return new LivePlaybackSnapshot
                {
                    IsPlaying = index >= 0,
                    IsTransitioning = _isTransitioning,
                    CurrentSong = index >= 0 ? _tracks[index].Name : string.Empty,
                    UpcomingSong = index >= 0 && index + 1 < _tracks.Count ? _tracks[index + 1].Name : string.Empty,
                    Elapsed = index >= 0 ? _stopwatch.Elapsed : TimeSpan.Zero,
                    Duration = index >= 0 ? _tracks[index].Duration : TimeSpan.Zero,
                    Message = _message,
                    CanPrevious = index > 0,
                    CanNext = index >= 0 && index + 1 < _tracks.Count,
                };
            }
        }

        public Task StartAsync(int index) => TransitionAsync(index, wasPrepared: false);

        public Task NextAsync()
        {
            lock (_sync)
                return _currentIndex >= 0 && _currentIndex + 1 < _tracks.Count
                    ? TransitionAsync(_currentIndex + 1, _preparedIndex == _currentIndex + 1)
                    : Task.CompletedTask;
        }

        public Task PreviousAsync()
        {
            lock (_sync)
                return _currentIndex > 0
                    ? TransitionAsync(_currentIndex - 1, _preparedIndex == _currentIndex - 1)
                    : Task.CompletedTask;
        }

        private async Task TransitionAsync(int index, bool wasPrepared)
        {
            if (index < 0 || index >= _tracks.Count || _disposed)
                return;

            int generation;
            CancellationToken token;
            lock (_sync)
            {
                generation = BeginGenerationLocked();
                token = _runCts!.Token;
                _isTransitioning = true;
                _message = "Preparing playback…";
            }
            Publish();

            await _transitionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsCurrent(generation, token)) return;

                if (!wasPrepared)
                {
                    if (!await SelectAsync(_tracks[index].Name, generation, token).ConfigureAwait(false)) return;
                    await Task.Delay(FirstSongPreparation, token).ConfigureAwait(false);
                }

                if (!IsCurrent(generation, token)) return;
                if (!await RedrawAsync(generation, token).ConfigureAwait(false)) return;

                lock (_sync)
                {
                    if (generation != _generation) return;
                    _currentIndex = index;
                    _preparedIndex = -1;
                    _isTransitioning = false;
                    _message = string.Empty;
                    _stopwatch.Restart();
                }
                Publish();
                _ = RunScheduleAsync(generation, token);
            }
            catch (OperationCanceledException) { }
            finally
            {
                _transitionGate.Release();
            }
        }

        public async Task StopAsync()
        {
            if (_disposed) return;
            int generation;
            CancellationToken token;
            lock (_sync)
            {
                generation = BeginGenerationLocked();
                token = _runCts!.Token;
                _isTransitioning = true;
                _message = "Stopping…";
            }
            Publish();

            await _transitionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsCurrent(generation, token)) return;
                if (!await SelectAsync(_offName, generation, token).ConfigureAwait(false)) return;
                if (!await RedrawAsync(generation, token).ConfigureAwait(false)) return;
                ClearPlayback(generation, string.Empty);
            }
            catch (OperationCanceledException) { }
            finally
            {
                _transitionGate.Release();
            }
        }

        private async Task RunScheduleAsync(int generation, CancellationToken token)
        {
            try
            {
                while (IsCurrent(generation, token))
                {
                    int current;
                    lock (_sync) current = _currentIndex;
                    if (current < 0) return;

                    TimeSpan duration = await EnsureDurationAsync(current, generation, token).ConfigureAwait(false);
                    if (duration <= TimeSpan.Zero)
                    {
                        FailDuration(current, generation);
                        return;
                    }

                    int next = current + 1;
                    if (next < _tracks.Count)
                    {
                        await DelayUntilAsync(duration - QueueLead, token).ConfigureAwait(false);
                        if (!IsCurrent(generation, token)) return;

                        lock (_sync)
                        {
                            if (_preparedIndex == next)
                                goto WaitForTrackEnd;
                        }

                        await _transitionGate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!IsCurrent(generation, token)) return;
                            if (!await SelectAsync(_tracks[next].Name, generation, token).ConfigureAwait(false)) return;
                            lock (_sync)
                            {
                                if (generation != _generation) return;
                                _preparedIndex = next;
                            }
                            Publish();
                        }
                        finally { _transitionGate.Release(); }

                    WaitForTrackEnd:
                        await DelayUntilAsync(duration, token).ConfigureAwait(false);
                        if (!IsCurrent(generation, token)) return;

                        await _transitionGate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!IsCurrent(generation, token)) return;
                            if (!await RedrawAsync(generation, token).ConfigureAwait(false)) return;
                            lock (_sync)
                            {
                                if (generation != _generation) return;
                                _currentIndex = next;
                                _preparedIndex = -1;
                                _message = string.Empty;
                                _stopwatch.Restart();
                            }
                            Publish();
                        }
                        finally { _transitionGate.Release(); }
                    }
                    else
                    {
                        await DelayUntilAsync(duration, token).ConfigureAwait(false);
                        if (!IsCurrent(generation, token)) return;

                        await _transitionGate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!IsCurrent(generation, token)) return;
                            if (!await SelectAsync(_offName, generation, token).ConfigureAwait(false)) return;
                            if (!await RedrawAsync(generation, token).ConfigureAwait(false)) return;
                            ClearPlayback(generation, string.Empty);
                        }
                        finally { _transitionGate.Release(); }
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task<TimeSpan> EnsureDurationAsync(int index, int generation, CancellationToken token)
        {
            string scdPath;
            lock (_sync)
            {
                if (_tracks[index].Duration > TimeSpan.Zero)
                    return _tracks[index].Duration;
                scdPath = _tracks[index].ScdPath;
            }

            if (string.IsNullOrWhiteSpace(scdPath))
                return TimeSpan.Zero;

            TimeSpan duration = await Task.Run(() => BPMDetector.GetDuration(scdPath), token).ConfigureAwait(false);
            if (!IsCurrent(generation, token))
                return TimeSpan.Zero;

            lock (_sync)
            {
                if (generation != _generation)
                    return TimeSpan.Zero;
                _tracks[index].Duration = duration;
            }
            Publish();
            return duration;
        }

        private void FailDuration(int index, int generation)
        {
            lock (_sync)
            {
                if (generation != _generation || _currentIndex != index)
                    return;
                _message = "Could not read this song's duration; automatic playback has stopped.";
                _preparedIndex = -1;
            }
            Publish();
        }

        private async Task DelayUntilAsync(TimeSpan target, CancellationToken token)
        {
            if (target < TimeSpan.Zero) target = TimeSpan.Zero;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                TimeSpan remaining;
                lock (_sync) remaining = target - _stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero) return;
                await Task.Delay(remaining, token).ConfigureAwait(false);
            }
        }

        private async Task<bool> SelectAsync(string option, int generation, CancellationToken token)
        {
            if (!IsCurrent(generation, token)) return false;
            var result = await PenumbraApi.SetModSetting(_modPath, _modName, _playlistName, option).ConfigureAwait(false);
            if (!IsCurrent(generation, token)) return false;
            return result == PenumbraApi.ApiResult.Success || Fail(result, "Penumbra could not select the song.", generation);
        }

        private async Task<bool> RedrawAsync(int generation, CancellationToken token)
        {
            if (!IsCurrent(generation, token)) return false;
            var result = await PenumbraApi.RedrawPlayer().ConfigureAwait(false);
            if (!IsCurrent(generation, token)) return false;
            return result == PenumbraApi.ApiResult.Success || Fail(result, "Penumbra could not redraw the player.", generation);
        }

        private bool Fail(PenumbraApi.ApiResult result, string message, int generation)
        {
            lock (_sync)
            {
                if (generation != _generation) return false;
                _message = result == PenumbraApi.ApiResult.NoAnswer
                    ? "Penumbra did not respond; automatic playback has stopped."
                    : message + " Automatic playback has stopped.";
                _preparedIndex = -1;
                _isTransitioning = false;
            }
            Publish();
            return false;
        }

        private void ClearPlayback(int generation, string message)
        {
            lock (_sync)
            {
                if (generation != _generation) return;
                _currentIndex = -1;
                _preparedIndex = -1;
                _isTransitioning = false;
                _message = message;
                _stopwatch.Reset();
            }
            Publish();
        }

        private int BeginGenerationLocked()
        {
            _runCts?.Cancel();
            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            _preparedIndex = -1;
            return ++_generation;
        }

        private bool IsCurrent(int generation, CancellationToken token) =>
            !token.IsCancellationRequested && generation == Volatile.Read(ref _generation);

        private void Publish() => Changed?.Invoke(Snapshot());

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_sync)
            {
                _runCts?.Cancel();
                _runCts?.Dispose();
                _runCts = null;
                _stopwatch.Stop();
            }
        }
    }
}
