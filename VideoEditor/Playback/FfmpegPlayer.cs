using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using NAudio.Wave;
using VideoEditor.Encoding;

namespace VideoEditor.Playback
{
    /// <summary>
    /// A small player built on ffmpeg.exe: one process decodes scaled BGRA frames, another decodes
    /// the audio mix as PCM for NAudio. Video is timed against the audio device's playback position
    /// (or a stopwatch when there's no audio), so they stay in sync.
    ///
    /// Seeking restarts the processes; ffmpeg's input seeking is frame-accurate, so the frame shown
    /// for time t is the first frame at or after t. While paused, seek requests are coalesced:
    /// only the latest one is decoded.
    /// </summary>
    public sealed class FfmpegPlayer : IDisposable
    {
        private const int SampleRate = 48000;
        private const int Channels = 2;
        private const int BytesPerSecond = SampleRate * Channels * 2;
        private const double MaxPlaybackFps = 60;

        private readonly string ffmpegPath;
        private readonly VideoSurface surface;

        private string? path;
        private MediaInfo? info;
        private int frameW, frameH;
        private double playbackFps = 30;

        private List<AudioTrackSettings> audioTracks = new();
        private bool muted;

        private Session? session;

        private readonly object seekGate = new();
        private double? pendingSeek;
        private bool seekRunning;

        /// <summary>Raised (on a background thread) for each frame shown, with its time.</summary>
        public event Action<double>? PositionChanged;
        /// <summary>Raised (on a background thread) when playback reaches the end or its stop point.</summary>
        public event Action? EndReached;

        public FfmpegPlayer(string ffmpegPath, VideoSurface surface)
        {
            this.ffmpegPath = ffmpegPath;
            this.surface = surface;
        }

        public double Position { get; private set; }
        public bool IsPlaying => session != null;
        public double Duration => info?.Duration ?? 0;

        /// <summary>Length of one source frame, for frame stepping.</summary>
        public double FrameDuration => 1.0 / SourceFps;

        public double SourceFps => info?.Video?.Fps is double f && f > 0 ? f : 30;

        public void Open(string inputPath, MediaInfo media)
        {
            Pause();
            path = inputPath;
            info = media;
            Position = 0;
            playbackFps = Math.Min(SourceFps, MaxPlaybackFps);

            // Decode at (about) the size it's displayed at: scaling in ffmpeg is cheap, and it keeps
            // the pipe and the per-frame copy small.
            FitFrameToSurface();
        }

        private void FitFrameToSurface()
        {
            var v = info!.Video!;
            int boxW = Math.Max(16, surface.ClientSize.Width), boxH = Math.Max(16, surface.ClientSize.Height);
            double scale = Math.Min(1.0, Math.Min((double)boxW / v.Width, (double)boxH / v.Height));
            frameW = Math.Max(2, (int)(v.Width * scale) & ~1);
            frameH = Math.Max(2, (int)(v.Height * scale) & ~1);
        }

        /// <summary>
        /// Call after the surface was resized: decodes at the new size from here on, so a bigger preview
        /// stays sharp. Playback restarts at the same spot; a paused frame is redrawn.
        /// </summary>
        public void SurfaceResized()
        {
            if (path == null || info?.Video == null) return;
            int oldW = frameW, oldH = frameH;
            FitFrameToSurface();
            if (frameW == oldW && frameH == oldH) return;

            if (session is Session s)
            {
                double? stopAt = s.StopAt;
                Pause();
                Play(stopAt);
            }
            else
            {
                ShowFrameAt(Position);
            }
        }

        public void SetAudio(IEnumerable<AudioTrackSettings> tracks, bool mute)
        {
            audioTracks = tracks.Select(t => new AudioTrackSettings { AudioIndex = t.AudioIndex, Include = t.Include, Volume = t.Volume }).ToList();
            muted = mute;
        }

        // ------------------------------------------------------------ paused frame display

        /// <summary>Moves the position without decoding a frame (e.g. right before <see cref="Play"/>).</summary>
        public void SetPosition(double t)
        {
            if (session != null) return;
            Position = Math.Clamp(t, 0, Duration);
        }

        /// <summary>Shows the frame at <paramref name="t"/>. Only call while paused.</summary>
        public void ShowFrameAt(double t)
        {
            if (path == null) return;
            t = Math.Clamp(t, 0, Duration);
            Position = t;

            lock (seekGate)
            {
                pendingSeek = t;
                if (seekRunning) return;
                seekRunning = true;
            }
            _ = Task.Run(SeekLoopAsync);
        }

        private async Task SeekLoopAsync()
        {
            while (true)
            {
                double t;
                lock (seekGate)
                {
                    if (pendingSeek is not double next)
                    {
                        seekRunning = false;
                        return;
                    }
                    t = next;
                    pendingSeek = null;
                }

                // Near the very end there may be no frame at or after t; step back until one decodes.
                foreach (double back in new[] { 0.0, 0.1, 0.5, 2.0 })
                {
                    if (await DecodeSingleFrameAsync(Math.Max(0, t - back)))
                        break;
                    lock (seekGate)
                        if (pendingSeek != null) break; // a newer request supersedes this one
                }
            }
        }

        private async Task<bool> DecodeSingleFrameAsync(double t)
        {
            string? p = path;
            if (p == null) return false;

            using var proc = StartFfmpeg(VideoArgs(p, t, singleFrame: true), out _);
            if (proc == null) return false;

            int frameBytes = frameW * frameH * 4;
            byte[] buf = ArrayPool<byte>.Shared.Rent(frameBytes);
            try
            {
                int read = await proc.StandardOutput.BaseStream.ReadAtLeastAsync(buf.AsMemory(0, frameBytes), frameBytes, throwOnEndOfStream: false);
                await proc.WaitForExitAsync();
                if (read < frameBytes) return false;

                surface.SetFrame(buf, frameW, frameH);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        // ------------------------------------------------------------ playback

        /// <summary>Plays from <see cref="Position"/>; stops by itself at <paramref name="stopAt"/> or the end.</summary>
        public void Play(double? stopAt = null)
        {
            if (path == null || session != null) return;
            lock (seekGate) pendingSeek = null; // a queued still frame would only flash over playback

            if (Position >= Duration - FrameDuration)
                Position = 0;

            var s = new Session(Position, stopAt, frameW, frameH, playbackFps);
            session = s;

            // Video
            s.VideoProc = StartFfmpeg(VideoArgs(path, Position, singleFrame: false), out _);
            if (s.VideoProc == null)
            {
                session = null;
                return;
            }
            s.VideoReader = new Thread(() => VideoReadLoop(s)) { IsBackground = true, Name = "Player video" };
            s.VideoReader.Start();

            // Audio
            List<string>? audioArgs = AudioArgs(path, Position);
            if (audioArgs != null)
            {
                s.AudioProc = StartFfmpeg(audioArgs, out _);
                if (s.AudioProc != null)
                {
                    s.AudioBuffer = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, Channels))
                    {
                        BufferDuration = TimeSpan.FromSeconds(2),
                        ReadFully = true, // keep the clock running through gaps and after the audio ends
                    };
                    s.AudioReader = new Thread(() => AudioReadLoop(s)) { IsBackground = true, Name = "Player audio" };
                    s.AudioReader.Start();
                }
            }

            s.Renderer = new Thread(() => RenderLoop(s)) { IsBackground = true, Name = "Player render" };
            s.Renderer.Start();
        }

        /// <summary>Stops playback, keeping the position of the last frame shown.</summary>
        public void Pause()
        {
            var s = session;
            if (s == null) return;
            session = null;

            s.Cts.Cancel();
            KillQuietly(s.VideoProc);
            KillQuietly(s.AudioProc);

            if (Thread.CurrentThread != s.Renderer) s.Renderer?.Join(1000);
            s.VideoReader?.Join(1000);
            s.AudioReader?.Join(1000);

            try { s.WaveOut?.Stop(); } catch (Exception ex) when (ex is InvalidOperationException or NAudio.MmException) { }
            s.WaveOut?.Dispose();
            s.VideoProc?.Dispose();
            s.AudioProc?.Dispose();

            while (s.Frames.TryTake(out var f))
                ArrayPool<byte>.Shared.Return(f.Data);

            if (s.LastShownPts is double pts)
                Position = pts;
        }

        private void VideoReadLoop(Session s)
        {
            int frameBytes = s.FrameW * s.FrameH * 4;
            var stream = s.VideoProc!.StandardOutput.BaseStream;
            long n = 0;
            try
            {
                while (!s.Cts.IsCancellationRequested)
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(frameBytes);
                    int read = stream.ReadAtLeast(buf.AsSpan(0, frameBytes), frameBytes, throwOnEndOfStream: false);
                    if (read < frameBytes)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                        break;
                    }
                    var frame = new Frame(buf, s.StartTime + n / s.Fps);
                    n++;
                    try
                    {
                        s.Frames.Add(frame, s.Cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally
            {
                s.Frames.CompleteAdding();
            }
        }

        private void AudioReadLoop(Session s)
        {
            var stream = s.AudioProc!.StandardOutput.BaseStream;
            var buffer = s.AudioBuffer!;
            byte[] chunk = new byte[BytesPerSecond / 20]; // 50 ms
            try
            {
                while (!s.Cts.IsCancellationRequested)
                {
                    int read = stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false);
                    if (read <= 0) break;
                    read -= read % 4; // whole stereo samples only

                    while (buffer.BufferLength - buffer.BufferedBytes < read)
                    {
                        if (s.Cts.Token.WaitHandle.WaitOne(10)) return;
                    }
                    buffer.AddSamples(chunk, 0, read);
                    if (read < chunk.Length) break;
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally
            {
                s.AudioEnded = true;
            }
        }

        private void RenderLoop(Session s)
        {
            var token = s.Cts.Token;

            // Pre-roll: wait for the first frame and a little audio, so neither starts late.
            var preroll = Stopwatch.StartNew();
            while (!token.IsCancellationRequested && preroll.ElapsedMilliseconds < 3000)
            {
                bool videoReady = s.Frames.Count > 0 || s.Frames.IsAddingCompleted;
                bool audioReady = s.AudioBuffer == null || s.AudioEnded || s.AudioBuffer.BufferedDuration.TotalMilliseconds >= 150;
                if (videoReady && audioReady) break;
                token.WaitHandle.WaitOne(5);
            }
            if (token.IsCancellationRequested) return;

            if (s.AudioBuffer != null)
            {
                try
                {
                    s.WaveOut = new WaveOutEvent { DesiredLatency = 120 };
                    s.WaveOut.Init(s.AudioBuffer);
                    s.WaveOut.Play();
                }
                catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException)
                {
                    // No usable audio device: play silently on the stopwatch clock.
                    s.WaveOut?.Dispose();
                    s.WaveOut = null;
                }
            }
            s.Clock.Start();

            double frameDur = 1.0 / s.Fps;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (!s.Frames.TryTake(out var f, 50, token))
                    {
                        if (s.Frames.IsCompleted) break; // end of video
                        continue;
                    }

                    if (s.StopAt is double stop && f.Pts >= stop)
                    {
                        ArrayPool<byte>.Shared.Return(f.Data);
                        break;
                    }

                    // Wait until it's due
                    bool show = true;
                    while (true)
                    {
                        double wait = f.Pts - s.Now();
                        if (wait <= 0.002) break;
                        if (token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Min(wait * 1000, 20))))
                        {
                            show = false;
                            break;
                        }
                    }

                    // Running late with newer frames waiting: skip this one to catch up.
                    if (show && s.Now() - f.Pts > frameDur * 1.5 && s.Frames.Count > 0)
                        show = false;

                    if (show)
                    {
                        surface.SetFrame(f.Data, s.FrameW, s.FrameH);
                        s.LastShownPts = f.Pts;
                        Position = f.Pts;
                        PositionChanged?.Invoke(f.Pts);
                    }
                    ArrayPool<byte>.Shared.Return(f.Data);
                }
            }
            catch (OperationCanceledException) { return; }

            if (!token.IsCancellationRequested)
                EndReached?.Invoke();
        }

        // ------------------------------------------------------------ ffmpeg arguments

        private List<string> VideoArgs(string input, double t, bool singleFrame)
        {
            var a = new List<string> { "-hide_banner", "-v", "error", "-nostdin" };
            if (!singleFrame)
                a.AddRange(new[] { "-hwaccel", "auto" }); // GPU decode for 4K/HEVC sources; falls back to CPU
            if (t > 0)
                a.AddRange(new[] { "-ss", TimeFormat.Arg(t) });
            a.AddRange(new[] { "-i", input, "-map", "0:v:0", "-an", "-sn", "-dn" });

            string scale = $"scale={frameW}:{frameH}:flags=bilinear,format=bgra";
            if (singleFrame)
            {
                a.AddRange(new[] { "-vf", scale, "-frames:v", "1" });
            }
            else
            {
                // Constant frame rate output, so frame n is at t + n/fps.
                a.AddRange(new[] { "-vf", $"fps={TimeFormat.Arg(playbackFps)}," + scale });
            }
            a.AddRange(new[] { "-f", "rawvideo", "-" });
            return a;
        }

        private List<string>? AudioArgs(string input, double t)
        {
            if (muted || info == null) return null;
            var tracks = audioTracks.Where(x => x.Include && x.AudioIndex < info.Audio.Count).ToList();
            if (tracks.Count == 0) return null;

            var a = new List<string> { "-hide_banner", "-v", "error", "-nostdin" };
            if (t > 0)
                a.AddRange(new[] { "-ss", TimeFormat.Arg(t) });
            a.AddRange(new[] { "-i", input, "-vn", "-sn", "-dn" });

            if (tracks.Count == 1 && tracks[0].Volume == 1.0)
            {
                a.AddRange(new[] { "-map", $"0:a:{tracks[0].AudioIndex}" });
            }
            else
            {
                a.AddRange(new[] { "-filter_complex", FfmpegCommandBuilder.BuildAudioFilter(tracks), "-map", "[aout]" });
            }

            a.AddRange(new[] { "-ac", Channels.ToString(), "-ar", SampleRate.ToString(), "-f", "s16le", "-" });
            return a;
        }

        private Process? StartFfmpeg(List<string> args, out string? error)
        {
            error = null;
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            try
            {
                var p = Process.Start(psi);
                if (p != null)
                {
                    // Drain stderr so a chatty ffmpeg can never block on a full pipe.
                    p.ErrorDataReceived += (_, e) => { if (e.Data != null) Debug.WriteLine("[player ffmpeg] " + e.Data); };
                    p.BeginErrorReadLine();
                }
                return p;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static void KillQuietly(Process? p)
        {
            try { if (p != null && !p.HasExited) p.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        public void Dispose() => Pause();

        // ------------------------------------------------------------ types

        private readonly record struct Frame(byte[] Data, double Pts);

        private sealed class Session
        {
            public Session(double startTime, double? stopAt, int frameW, int frameH, double fps)
            {
                StartTime = startTime;
                StopAt = stopAt;
                FrameW = frameW;
                FrameH = frameH;
                Fps = fps;
            }

            public double StartTime { get; }
            public double? StopAt { get; }
            public int FrameW { get; }
            public int FrameH { get; }
            public double Fps { get; }

            public readonly CancellationTokenSource Cts = new();
            public readonly BlockingCollection<Frame> Frames = new(new ConcurrentQueue<Frame>(), 6);
            public readonly Stopwatch Clock = new();

            public Process? VideoProc, AudioProc;
            public Thread? VideoReader, AudioReader, Renderer;
            public BufferedWaveProvider? AudioBuffer;
            public WaveOutEvent? WaveOut;
            public volatile bool AudioEnded;
            public double? LastShownPts;

            /// <summary>Current playback time: the audio device's position when there's audio, else a stopwatch.</summary>
            public double Now()
            {
                var wo = WaveOut;
                if (wo != null)
                {
                    try { return StartTime + wo.GetPosition() / (double)BytesPerSecond; }
                    catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException) { }
                }
                return StartTime + Clock.Elapsed.TotalSeconds;
            }
        }
    }
}
