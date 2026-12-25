using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using SnipPin.Models;

namespace SnipPin.Services;

/// <summary>
/// Viewport-aware playback coordinator for animated GIFs and MP4 videos on the Reference Board.
/// Caps simultaneous active video decoders (4) and GIF animations (12), automatically pausing
/// off-screen items to keep CPU and RAM usage low.
/// </summary>
public sealed class BoardMediaHost : IDisposable
{
    private const int MaxActiveVideos = 4;
    private const int MaxActiveGifs = 12;

    private readonly string _projectDir;
    private readonly ConcurrentDictionary<string, GifPlaybackState> _gifs = new();
    private readonly ConcurrentDictionary<string, VideoPlaybackState> _videos = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _gifTicker;
    private HashSet<string> _visibleIds = new();
    private int _dirtyFlag;

    public event Action? FrameUpdated;

    public BoardMediaHost(string projectDir)
    {
        _projectDir = projectDir;
        _gifTicker = new Thread(GifLoop)
        {
            IsBackground = true,
            Name = "SnipPin_Board_GifTicker"
        };
        _gifTicker.Start();
    }

    public void SyncVisibleItems(IEnumerable<BoardItem> items, HashSet<string> visibleIds)
    {
        _visibleIds = visibleIds;

        int activeVideos = 0;
        int activeGifs = 0;

        foreach (var item in items)
        {
            bool visible = visibleIds.Contains(item.Id) && !item.Missing;

            if (item.Type == BoardItemType.Gif)
            {
                if (visible && item.AutoPlay && activeGifs < MaxActiveGifs)
                {
                    activeGifs++;
                    EnsureGifLoaded(item);
                    if (_gifs.TryGetValue(item.Id, out var gs))
                        gs.IsPaused = false;
                }
                else if (_gifs.TryGetValue(item.Id, out var gs))
                {
                    gs.IsPaused = true;
                }
            }
            else if (item.Type == BoardItemType.Video)
            {
                if (visible && item.AutoPlay && activeVideos < MaxActiveVideos)
                {
                    activeVideos++;
                    EnsureVideoStarted(item);
                    if (_videos.TryGetValue(item.Id, out var vs))
                    {
                        vs.Loop = item.Loop;
                        vs.PlaybackRate = Math.Clamp(item.PlaybackRate, 0.25, 4.0);
                        vs.IsViewportVisible = true;
                    }
                }
                else if (_videos.TryGetValue(item.Id, out var vs))
                {
                    vs.IsViewportVisible = false;
                }
            }
        }
    }

    public BitmapSource? GetActiveFrame(string itemId)
    {
        if (_gifs.TryGetValue(itemId, out var gs))
            return gs.CurrentFrame;
        if (_videos.TryGetValue(itemId, out var vs))
            return vs.CurrentFrame;
        return null;
    }

    public (bool IsPlaying, double PositionSeconds, double DurationSeconds) GetVideoState(string itemId)
    {
        if (_videos.TryGetValue(itemId, out var vs))
            return (!vs.UserPaused && vs.IsViewportVisible, vs.PositionSeconds, vs.DurationSeconds);
        return (false, 0, 0);
    }

    public bool TogglePlayPause(BoardItem item)
    {
        if (item.Type == BoardItemType.Gif)
        {
            item.AutoPlay = !item.AutoPlay;
            if (item.AutoPlay)
                EnsureGifLoaded(item);
            if (_gifs.TryGetValue(item.Id, out var gs))
                gs.IsPaused = !item.AutoPlay;
            return item.AutoPlay;
        }
        if (item.Type == BoardItemType.Video)
        {
            item.AutoPlay = !item.AutoPlay;
            if (item.AutoPlay)
                EnsureVideoStarted(item);
            if (_videos.TryGetValue(item.Id, out var vs))
                vs.UserPaused = !item.AutoPlay;
            return item.AutoPlay;
        }
        return false;
    }

    public void SeekVideo(BoardItem item, double seconds)
    {
        if (item.Type != BoardItemType.Video) return;
        EnsureVideoStarted(item);
        if (_videos.TryGetValue(item.Id, out var vs))
            vs.RequestSeek(seconds);
    }

    public void UpdateVideoOptions(BoardItem item)
    {
        if (_videos.TryGetValue(item.Id, out var vs))
        {
            vs.Loop = item.Loop;
            vs.PlaybackRate = Math.Clamp(item.PlaybackRate, 0.25, 4.0);
        }
    }

    public void RemoveItem(string itemId)
    {
        _gifs.TryRemove(itemId, out _);
        if (_videos.TryRemove(itemId, out var vs))
            vs.Dispose();
    }

    private void EnsureGifLoaded(BoardItem item)
    {
        if (_gifs.ContainsKey(item.Id)) return;
        var state = new GifPlaybackState { IsPaused = !item.AutoPlay };
        if (!_gifs.TryAdd(item.Id, state)) return;

        string fullPath = BoardStorageService.ResolveItemPath(_projectDir, item);
        _ = Task.Run(() =>
        {
            try
            {
                if (!File.Exists(fullPath)) return;
                var frames = GifCompositor.DecodeAllFrames(fullPath, maxFrames: 240, maxDecodeWidth: 960);
                if (frames.Count > 0)
                {
                    state.Frames = frames;
                    state.CurrentFrame = frames[0].Image;
                    state.LastSwitchMs = Environment.TickCount64;
                    NotifyFrame();
                }
            }
            catch { }
        });
    }

    private void EnsureVideoStarted(BoardItem item)
    {
        if (_videos.ContainsKey(item.Id)) return;
        string fullPath = BoardStorageService.ResolveItemPath(_projectDir, item);
        if (!File.Exists(fullPath)) return;

        var state = new VideoPlaybackState(fullPath, item.Loop, item.PlaybackRate, !item.AutoPlay, NotifyFrame);
        if (!_videos.TryAdd(item.Id, state))
        {
            state.Dispose();
            return;
        }
        state.Start();
    }

    private void GifLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            bool changed = false;

            foreach (var kv in _gifs)
            {
                var st = kv.Value;
                if (st.IsPaused || st.Frames == null || st.Frames.Count <= 1)
                    continue;

                var frame = st.Frames[st.FrameIndex];
                if (now - st.LastSwitchMs >= frame.DelayMs)
                {
                    st.FrameIndex = (st.FrameIndex + 1) % st.Frames.Count;
                    st.CurrentFrame = st.Frames[st.FrameIndex].Image;
                    st.LastSwitchMs = now;
                    changed = true;
                }
            }

            if (changed) NotifyFrame();
            Thread.Sleep(25);
        }
    }

    private void NotifyFrame()
    {
        if (Interlocked.Exchange(ref _dirtyFlag, 1) == 0)
        {
            try { FrameUpdated?.Invoke(); }
            finally { Interlocked.Exchange(ref _dirtyFlag, 0); }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var kv in _videos)
            kv.Value.Dispose();
        _videos.Clear();
        _gifs.Clear();
        _cts.Dispose();
    }

    private sealed class GifPlaybackState
    {
        public List<GifFrameData>? Frames;
        public int FrameIndex;
        public long LastSwitchMs;
        public volatile bool IsPaused;
        public volatile BitmapSource? CurrentFrame;
    }

    private sealed class VideoPlaybackState : IDisposable
    {
        private readonly string _path;
        private readonly Action _onFrame;
        private readonly CancellationTokenSource _cts = new();
        private Thread? _thread;
        private double _pendingSeek = -1;
        private readonly object _seekLock = new();

        public volatile bool Loop;
        public double PlaybackRate;
        public volatile bool UserPaused;
        public volatile bool IsViewportVisible = true;
        public volatile BitmapSource? CurrentFrame;
        public double PositionSeconds;
        public double DurationSeconds;

        public VideoPlaybackState(string path, bool loop, double playbackRate, bool userPaused, Action onFrame)
        {
            _path = path;
            Loop = loop;
            PlaybackRate = Math.Clamp(playbackRate, 0.25, 4.0);
            UserPaused = userPaused;
            _onFrame = onFrame;
        }

        public void Start()
        {
            _thread = new Thread(DecodeLoop)
            {
                IsBackground = true,
                Name = "SnipPin_Board_VideoDecoder"
            };
            _thread.Start();
        }

        public void RequestSeek(double seconds)
        {
            lock (_seekLock) _pendingSeek = Math.Max(0, seconds);
        }

        private void DecodeLoop()
        {
            MediaFoundationVideoReader? reader = null;
            try
            {
                reader = new MediaFoundationVideoReader(_path);
                DurationSeconds = reader.DurationSeconds;

                // Show first frame immediately
                var first = reader.ReadNextFrame(out double ts0);
                if (first != null)
                {
                    CurrentFrame = first;
                    PositionSeconds = ts0;
                    _onFrame();
                }

                var sw = Stopwatch.StartNew();
                double anchorMediaTs = ts0;
                long anchorWallMs = sw.ElapsedMilliseconds;
                var token = _cts.Token;

                while (!token.IsCancellationRequested)
                {
                    double seekTarget = -1;
                    lock (_seekLock)
                    {
                        if (_pendingSeek >= 0)
                        {
                            seekTarget = _pendingSeek;
                            _pendingSeek = -1;
                        }
                    }

                    if (seekTarget >= 0)
                    {
                        reader.Seek(seekTarget);
                        var sf = reader.ReadNextFrame(out double newTs);
                        if (sf != null)
                        {
                            CurrentFrame = sf;
                            PositionSeconds = newTs;
                            anchorMediaTs = newTs;
                            anchorWallMs = sw.ElapsedMilliseconds;
                            _onFrame();
                        }
                        continue;
                    }

                    if (UserPaused || !IsViewportVisible)
                    {
                        Thread.Sleep(40);
                        anchorMediaTs = PositionSeconds;
                        anchorWallMs = sw.ElapsedMilliseconds;
                        continue;
                    }

                    var frame = reader.ReadNextFrame(out double ts);
                    if (frame == null || reader.EndOfStream)
                    {
                        if (Loop)
                        {
                            reader.Seek(0);
                            anchorMediaTs = 0;
                            anchorWallMs = sw.ElapsedMilliseconds;
                            continue;
                        }
                        UserPaused = true;
                        Thread.Sleep(40);
                        continue;
                    }

                    double rate = Math.Clamp(PlaybackRate, 0.25, 4.0);
                    double mediaElapsed = Math.Max(0, ts - anchorMediaTs) / rate;
                    double targetWallMs = anchorWallMs + mediaElapsed * 1000.0;
                    double waitMs = targetWallMs - sw.ElapsedMilliseconds;
                    if (waitMs > 2)
                    {
                        int sleep = (int)Math.Min(120, waitMs);
                        Thread.Sleep(sleep);
                    }
                    else if (waitMs < -250)
                    {
                        // Re-sync clock if decoder fell behind
                        anchorMediaTs = ts;
                        anchorWallMs = sw.ElapsedMilliseconds;
                    }

                    CurrentFrame = frame;
                    PositionSeconds = ts;
                    _onFrame();
                }
            }
            catch { }
            finally
            {
                reader?.Dispose();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _thread?.Join(600); } catch { }
            _cts.Dispose();
        }
    }
}
