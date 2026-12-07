using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace LibreSpotUWP.Services
{
    // One source, one ring consumer. Never manufacture silence to satisfy a
    // request: starvation is reported as buffering while the producer recovers.
    internal sealed class PlatformPcmSource : IDisposable
    {
        // Far beyond any listening session; see the Duration comment below.
        internal static readonly TimeSpan PlatformSourceDuration = TimeSpan.FromDays(30);

        private readonly Func<int, byte[]> _read;
        private readonly Func<int> _available;
        private readonly Func<string> _ringState;
        private readonly PcmStreamTimeline _timeline;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly SemaphoreSlim _samples = new SemaphoreSlim(1, 1);
        private readonly object _enabledLock = new object();
        private TaskCompletionSource<bool> _enabled = NewSignal();
        private readonly int _sampleBytes;
        private readonly Task _cancelled;
        private int _disposed;
        private int _pendingRequests;
        private int _discontinuous = 1;
        private readonly PcmDeliveryDiagnostics _diagnostics = new PcmDeliveryDiagnostics();
        private readonly Timer _diagnosticTimer;
        public MediaStreamSource Stream { get; }
        public MediaSource Source { get; }

        public PlatformPcmSource(AudioEncodingProperties properties, Func<int, byte[]> read, Func<int> available, Func<string> ringState)
        {
            _read = read;
            _available = available;
            _ringState = ringState;
            _cancelled = Task.Delay(Timeout.Infinite, _lifetime.Token);
            _timeline = new PcmStreamTimeline((int)properties.SampleRate, (int)properties.ChannelCount, (int)properties.BitsPerSample);
            _sampleBytes = Math.Max(1, (int)properties.SampleRate / 50) * _timeline.FrameBytes;
            LogService.BackendStage("pcm.descriptor.create");
            var descriptor = new AudioStreamDescriptor(properties);
            LogService.BackendStage("pcm.stream.create");
            Stream = new MediaStreamSource(descriptor);
            LogService.BackendStage("pcm.stream.can-seek");
            Stream.CanSeek = false;
            LogService.BackendStage("pcm.stream.duration");
            // This source is an unbounded, real-time Spotify session spanning
            // multiple tracks. Microsoft defines the network-reservation rule
            // for MediaStreamSource only for a non-zero Duration: the network
            // may enter power saving once the buffered range covers
            // 0..Duration. With Duration=0 that behaviour is unspecified, and
            // the 1.0.34/1.0.35 Lumia logs show the app's sockets losing the
            // network in Connected Standby while PCM was still playing. A long
            // non-zero Duration plus the truthful, always-partial buffered
            // range below keeps the source inside the documented contract.
            // The lock-screen timeline is published manually through SMTC, so
            // this value is not shown to the user.
            Stream.Duration = PlatformSourceDuration;
            // Duration alone does not mark the stream as live; do so
            // explicitly when the OS contract supports it.
            LogService.BackendStage("pcm.stream.live-capability");
            if (ApiInformation.IsPropertyPresent("Windows.Media.Core.MediaStreamSource", "IsLive"))
            {
                LogService.BackendStage("pcm.stream.live-enable");
                Stream.IsLive = true;
            }
            else
            {
                LogService.Info("Platform PCM source is live; this Windows version has no MediaStreamSource.IsLive property.");
            }
            LogService.BackendStage("pcm.stream.buffer-time");
            Stream.BufferTime = TimeSpan.FromMilliseconds(40);
            LogService.BackendStage("pcm.stream.events");
            Stream.Starting += OnStarting;
            Stream.SampleRequested += OnSampleRequested;
            Stream.Paused += OnPaused;
            Stream.Closed += OnClosed;
            LogService.BackendStage("pcm.media-source.create");
            Source = MediaSource.CreateFromMediaStreamSource(Stream);
            LogService.BackendStage("pcm.media-source.created");
            _diagnosticTimer = new Timer(_ => TraceState("heartbeat"), null, 5000, 5000);
        }

        private void OnPaused(MediaStreamSource sender, object args) => TraceState("source-paused");
        private void OnClosed(MediaStreamSource sender, MediaStreamSourceClosedEventArgs args) => TraceState("source-closed-" + args.Request.Reason);

        private void TraceState(string reason)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                LogService.Info($"Platform PCM diagnostic; reason={reason}, {_diagnostics.Snapshot()}, pending={Volatile.Read(ref _pendingRequests)}, availableBytes={_available()}, positionMs={_timeline.Position.TotalMilliseconds:F0}, ring={_ringState()}.");
            }
            catch (Exception ex) { LogService.Warn($"Platform PCM diagnostic failed: HRESULT=0x{ex.HResult:X8}."); }
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public void SetEnabled(bool enabled)
        {
            lock (_enabledLock)
            {
                if (enabled) _enabled.TrySetResult(true);
                else if (_enabled.Task.IsCompleted) _enabled = NewSignal();
            }
        }

        public void MarkDiscontinuity() => Interlocked.Exchange(ref _discontinuous, 1);

        private void OnStarting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args)
        {
            TraceState("source-starting");
            // A resumed live source continues its own monotonic PCM timeline.
            args.Request.SetActualStartPosition(_timeline.Position);
        }

        private async void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            _diagnostics.Requested();
            var deferral = args.Request.GetDeferral();
            bool acquired = false;
            // MF normally serializes audio requests. Bound ownership even if a
            // faulty/replaced source submits additional overlapping requests.
            if (Interlocked.Increment(ref _pendingRequests) > 2)
            {
                Interlocked.Decrement(ref _pendingRequests);
                args.Request.Sample = null;
                deferral.Complete();
                return;
            }
            try
            {
                await _samples.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                acquired = true;
                while (!_lifetime.IsCancellationRequested)
                {
                    Task enabled;
                    lock (_enabledLock) enabled = _enabled.Task;
                    if (await Task.WhenAny(enabled, _cancelled).ConfigureAwait(false) != enabled)
                        break;
                    _lifetime.Token.ThrowIfCancellationRequested();
                    var startupVersion = WinRtDealerTransport.StartupVersion;
                    var data = _read(_sampleBytes);
                    if (data != null && data.Length != 0)
                    {
                        var start = _timeline.Position;
                        var duration = _timeline.Advance(data.Length);
                        var sample = MediaStreamSample.CreateFromBuffer(data.AsBuffer(), start);
                        sample.Duration = duration;
                        sample.Discontinuous = Interlocked.Exchange(ref _discontinuous, 0) != 0;
                        // This range comes from audible PCM actually buffered,
                        // never from the old synthetic 24-hour silent source.
                        sender.SetBufferedRange(start, _timeline.BufferedEnd(_available()));
                        args.Request.Sample = sample;
                        _diagnostics.Delivered(data.Length);
                        WinRtDealerTransport.PcmDelivered(startupVersion);
                        return;
                    }
                    args.Request.ReportSampleProgress(0);
                    await Task.Delay(20, _lifetime.Token).ConfigureAwait(false);
                }
                args.Request.Sample = null;
            }
            catch (OperationCanceledException) { args.Request.Sample = null; }
            catch (Exception ex)
            {
                LogService.Warn($"Platform PCM sample failed: {ex.Message}");
                sender.NotifyError(MediaStreamSourceErrorStatus.Other);
            }
            finally
            {
                if (acquired) _samples.Release();
                Interlocked.Decrement(ref _pendingRequests);
                deferral.Complete();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Stream.Starting -= OnStarting;
            Stream.SampleRequested -= OnSampleRequested;
            Stream.Paused -= OnPaused;
            Stream.Closed -= OnClosed;
            _diagnosticTimer?.Dispose();
            _lifetime.Cancel();
            // Pending MF deferrals retain this object until they finish. Do not
            // dispose their semaphore/token underneath an awaited continuation.
        }
    }
}
