using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pickles_Playlist_Editor.Utils
{
    internal enum LiveRepeatMode
    {
        None,
        Song,
        Playlist,
    }

    /// <summary>One song in the current Live Playback order.</summary>
    internal sealed class LiveTrack
    {
        public string Name { get; init; } = string.Empty;
        public string ScdPath { get; init; } = string.Empty;
        public TimeSpan Duration { get; set; }
        public bool? HasBuiltInLoop { get; set; }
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
        public LiveRepeatMode RepeatMode { get; init; }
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
        private IReadOnlyList<LiveTrack> _tracks;
        private readonly IReadOnlyList<LiveTrack> _originalTracks;
        private LiveRepeatMode _repeatMode;
        private bool _shuffleEnabled;
        private bool _shuffleNeedsCycleStartApply;
        private TaskCompletionSource<bool> _repeatModeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
            string offName, IReadOnlyList<LiveTrack> tracks, IReadOnlyList<LiveTrack> originalTracks,
            LiveRepeatMode repeatMode, bool shuffleEnabled)
        {
            _modPath = modPath;
            _modName = modName;
            _playlistName = playlistName;
            _offName = offName;
            _tracks = tracks.ToArray();
            _originalTracks = originalTracks.ToArray();
            _repeatMode = repeatMode;
            _shuffleEnabled = shuffleEnabled;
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
                    UpcomingSong = GetUpcomingSongLocked(index),
                    Elapsed = index >= 0 ? _stopwatch.Elapsed : TimeSpan.Zero,
                    Duration = index >= 0 ? _tracks[index].Duration : TimeSpan.Zero,
                    Message = _message,
                    CanPrevious = index > 0 || (_repeatMode == LiveRepeatMode.Playlist && _tracks.Count > 1),
                    CanNext = index >= 0 && (index + 1 < _tracks.Count || (_repeatMode == LiveRepeatMode.Playlist && _tracks.Count > 1)),
                    RepeatMode = _repeatMode,
                };
            }
        }

        public Task StartAsync(int index) => TransitionAsync(index, wasPrepared: false);

        public void SetRepeatMode(LiveRepeatMode repeatMode)
        {
            TaskCompletionSource<bool> changed;
            lock (_sync)
            {
                if (_repeatMode == repeatMode) return;
                _repeatMode = repeatMode;
                changed = _repeatModeChanged;
                _repeatModeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            changed.TrySetResult(true);
            Publish();
        }

        public async Task SetShuffleAsync(bool enabled)
        {
            if (_disposed) return;
            await _transitionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    if (_shuffleEnabled == enabled) return;

                    int pinnedThrough = _preparedIndex >= 0 ? _preparedIndex : _currentIndex;
                    bool queuedAcrossWrap = _preparedIndex >= 0 && _preparedIndex < _currentIndex;
                    bool atPlaylistEnd = _currentIndex == _tracks.Count - 1 && _repeatMode == LiveRepeatMode.Playlist;
                    if (queuedAcrossWrap || atPlaylistEnd)
                    {
                        _shuffleNeedsCycleStartApply = true;
                        _shuffleEnabled = enabled;
                    }
                    else
                    {
                        ReorderRemainingLocked(pinnedThrough, enabled);
                        _shuffleEnabled = enabled;
                    }
                }
                Publish();
            }
            finally
            {
                _transitionGate.Release();
            }
        }

        public Task NextAsync()
        {
            lock (_sync)
            {
                int next = _currentIndex + 1;
                if (_currentIndex >= 0 && next >= _tracks.Count && _repeatMode == LiveRepeatMode.Playlist)
                    next = 0;
                return _currentIndex >= 0 && next < _tracks.Count &&
                    (next != _currentIndex || _repeatMode == LiveRepeatMode.Playlist)
                    ? TransitionAsync(next, _preparedIndex == next)
                    : Task.CompletedTask;
            }
        }

        public Task PreviousAsync()
        {
            lock (_sync)
            {
                int previous = _currentIndex - 1;
                if (_currentIndex == 0 && _repeatMode == LiveRepeatMode.Playlist)
                    previous = _tracks.Count - 1;
                return _currentIndex >= 0 && previous >= 0 &&
                    (previous != _currentIndex || _repeatMode == LiveRepeatMode.Playlist)
                    ? TransitionAsync(previous, _preparedIndex == previous)
                    : Task.CompletedTask;
            }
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
                    LiveRepeatMode repeatMode;
                    lock (_sync)
                    {
                        current = _currentIndex;
                        repeatMode = _repeatMode;
                    }
                    if (current < 0) return;

                    bool repeatCurrent = IsRepeatCurrent(repeatMode);
                    if (repeatCurrent && await EnsureBuiltInLoopAsync(current, generation, token).ConfigureAwait(false))
                    {
                        // Duration is display-only when the SCD itself loops; a failed duration
                        // read must not stop a song that Penumbra is already looping natively.
                        await EnsureDurationAsync(current, generation, token).ConfigureAwait(false);
                        await WaitForRepeatModeChangeAsync(repeatMode, generation, token).ConfigureAwait(false);
                        continue;
                    }

                    TimeSpan duration = await EnsureDurationAsync(current, generation, token).ConfigureAwait(false);
                    if (duration <= TimeSpan.Zero)
                    {
                        FailDuration(current, generation);
                        return;
                    }

                    if (repeatCurrent)
                    {
                        await DelayUntilAsync(duration, token).ConfigureAwait(false);
                        if (!IsCurrent(generation, token)) return;

                        bool stillRepeating;
                        lock (_sync) stillRepeating = IsRepeatCurrent(_repeatMode);
                        if (!stillRepeating) continue;

                        await _transitionGate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!IsCurrent(generation, token)) return;
                            lock (_sync) stillRepeating = IsRepeatCurrent(_repeatMode);
                            if (!stillRepeating) continue;
                            if (!await RedrawAsync(generation, token).ConfigureAwait(false)) return;
                            lock (_sync)
                            {
                                if (generation != _generation) return;
                                _message = string.Empty;
                                _stopwatch.Restart();
                            }
                            Publish();
                        }
                        finally { _transitionGate.Release(); }
                        continue;
                    }

                    int next = current + 1;
                    if (next >= _tracks.Count && repeatMode == LiveRepeatMode.Playlist)
                        next = 0;

                    if (next < _tracks.Count)
                    {
                        await DelayUntilAsync(duration - QueueLead, token).ConfigureAwait(false);
                        if (!IsCurrent(generation, token)) return;

                        bool alreadyPrepared;
                        bool settingsChanged;
                        lock (_sync)
                        {
                            alreadyPrepared = _preparedIndex == next;
                            settingsChanged = _repeatMode != repeatMode;
                        }
                        if (settingsChanged && !alreadyPrepared) continue;

                        if (!alreadyPrepared)
                        {
                            await _transitionGate.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                if (!IsCurrent(generation, token)) return;
                                lock (_sync)
                                {
                                    alreadyPrepared = _preparedIndex == next;
                                    settingsChanged = _repeatMode != repeatMode;
                                }
                                if (!alreadyPrepared && !settingsChanged)
                                {
                                    if (!await SelectAsync(_tracks[next].Name, generation, token).ConfigureAwait(false)) return;
                                    lock (_sync)
                                    {
                                        if (generation != _generation) return;
                                        _preparedIndex = next;
                                    }
                                    Publish();
                                }
                            }
                            finally { _transitionGate.Release(); }
                        }
                        if (settingsChanged && !alreadyPrepared) continue;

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
                                if (next == 0 && _shuffleNeedsCycleStartApply)
                                {
                                    ReorderRemainingLocked(0, _shuffleEnabled);
                                    _shuffleNeedsCycleStartApply = false;
                                }
                            }
                            Publish();
                        }
                        finally { _transitionGate.Release(); }
                    }
                    else
                    {
                        await DelayUntilAsync(duration, token).ConfigureAwait(false);
                        if (!IsCurrent(generation, token)) return;

                        bool modeUnchanged;
                        lock (_sync) modeUnchanged = _repeatMode == repeatMode;
                        if (!modeUnchanged) continue;

                        await _transitionGate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!IsCurrent(generation, token)) return;
                            lock (_sync) modeUnchanged = _repeatMode == repeatMode;
                            if (!modeUnchanged) continue;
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

        private string GetUpcomingSongLocked(int index)
        {
            if (index < 0) return string.Empty;
            if (index + 1 < _tracks.Count) return _tracks[index + 1].Name;
            return _repeatMode == LiveRepeatMode.Playlist && _tracks.Count > 0
                ? _tracks[0].Name
                : string.Empty;
        }

        private bool IsRepeatCurrent(LiveRepeatMode repeatMode) =>
            repeatMode == LiveRepeatMode.Song ||
            (repeatMode == LiveRepeatMode.Playlist && _tracks.Count == 1);

        private async Task WaitForRepeatModeChangeAsync(LiveRepeatMode expectedMode, int generation, CancellationToken token)
        {
            Task changed;
            lock (_sync)
            {
                if (_repeatMode != expectedMode || generation != _generation)
                    return;
                changed = _repeatModeChanged.Task;
            }

            Task cancelled = Task.Delay(Timeout.InfiniteTimeSpan, token);
            await Task.WhenAny(changed, cancelled).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        private static void ShuffleInPlace(LiveTrack[] tracks)
        {
            for (int i = tracks.Length - 1; i > 0; i--)
            {
                int j = Random.Shared.Next(i + 1);
                (tracks[i], tracks[j]) = (tracks[j], tracks[i]);
            }
        }

        private void ReorderRemainingLocked(int pinnedThrough, bool shuffle)
        {
            LiveTrack[] prefix = _tracks.Take(pinnedThrough + 1).ToArray();
            LiveTrack[] remaining = _tracks.Skip(pinnedThrough + 1).ToArray();
            if (shuffle)
            {
                ShuffleInPlace(remaining);
            }
            else
            {
                var originalOrder = _originalTracks
                    .Select((track, index) => (track, index))
                    .ToDictionary(pair => pair.track, pair => pair.index);
                Array.Sort(remaining, (left, right) => originalOrder[left].CompareTo(originalOrder[right]));
            }
            _tracks = prefix.Concat(remaining).ToArray();
        }

        private async Task<bool> EnsureBuiltInLoopAsync(int index, int generation, CancellationToken token)
        {
            string path;
            lock (_sync)
            {
                if (_tracks[index].HasBuiltInLoop.HasValue)
                    return _tracks[index].HasBuiltInLoop == true;
                path = _tracks[index].ScdPath;
            }

            bool hasLoop = false;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    hasLoop = await Task.Run(() => ScdLoopDetector.HasBuiltInLoop(path), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch { hasLoop = false; }
            }

            if (!IsCurrent(generation, token)) return false;
            lock (_sync)
            {
                if (generation != _generation) return false;
                _tracks[index].HasBuiltInLoop = hasLoop;
            }
            return hasLoop;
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
