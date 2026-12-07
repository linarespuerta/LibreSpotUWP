using System;
using System.Threading;
using System.Threading.Tasks;

namespace LibreSpotUWP.Services.HomeAssistant
{
    // One connection attempt, as seen by the reconnect loop. The WinRT implementation owns the socket.
    internal interface IHaLinkConnection : IDisposable
    {
        // Runs until the link ends and returns why. Calls `established(standby)` once Home Assistant has
        // kept the link open past the hello (a rejected hello closes before that).
        Task<HaLinkFailure> RunAsync(Action<string> established);
    }

    // Backoff bookkeeping: failures only reset after a connection that stayed up for a while, so a server
    // that accepts and immediately closes is retried with growing delays, not once a second forever.
    internal sealed class HaReconnectBackoff
    {
        public static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(30);
        private int _attempt;

        public int Attempt { get { return _attempt; } }

        public TimeSpan Next(HaLinkFailure failure, TimeSpan connectedFor, double jitter)
        {
            if (connectedFor >= StableAfter) _attempt = 0;
            var delay = HaLinkPolicy.RetryDelay(_attempt, jitter, failure);
            if (_attempt < int.MaxValue) _attempt++;
            return delay;
        }
    }

    internal sealed class HaLinkRunnerOptions
    {
        public Func<CancellationToken, IHaLinkConnection> CreateConnection { get; set; }
        public Action<HaLinkStatus, HaLinkFailure, string> SetStatus { get; set; }
        public Func<DateTime> UtcNow { get; set; }
        public Func<double> Jitter { get; set; }
        public Func<TimeSpan, CancellationToken, Task> Delay { get; set; }
        public Action<string> Log { get; set; }
    }

    // The reconnect loop, independent of WinRT. A cancelled loop never starts another connection and
    // never publishes itself as current, so a loop that is slow to stop cannot overlap a new one.
    internal sealed class HaLinkRunner
    {
        private readonly HaLinkRunnerOptions _options;
        private readonly object _sync = new object();
        private IHaLinkConnection _current;
        private TaskCompletionSource<bool> _retryNow = NewSignal();

        public HaLinkRunner(HaLinkRunnerOptions options)
        {
            if (options == null || options.CreateConnection == null || options.SetStatus == null)
                throw new ArgumentException("CreateConnection and SetStatus are required.", nameof(options));
            _options = options;
            if (_options.UtcNow == null) _options.UtcNow = () => DateTime.UtcNow;
            if (_options.Delay == null) _options.Delay = Task.Delay;
            if (_options.Jitter == null)
            {
                var random = new Random();
                _options.Jitter = () => { lock (random) return random.NextDouble(); };
            }
        }

        public IHaLinkConnection Current { get { lock (_sync) return _current; } }

        // Network came back or the app resumed: end the current backoff wait early.
        public void RetrySoon()
        {
            TaskCompletionSource<bool> signal;
            lock (_sync)
            {
                signal = _retryNow;
                _retryNow = NewSignal();
            }
            signal.TrySetResult(true);
        }

        public async Task RunAsync(CancellationToken token)
        {
            var backoff = new HaReconnectBackoff();
            while (!token.IsCancellationRequested)
            {
                IHaLinkConnection connection;
                lock (_sync)
                {
                    if (token.IsCancellationRequested) return;
                    connection = _options.CreateConnection(token);
                    _current = connection;
                }
                _options.SetStatus(HaLinkStatus.Connecting, HaLinkFailure.None, null);

                DateTime? establishedAt = null;
                HaLinkFailure failure;
                try
                {
                    failure = await connection.RunAsync(standby =>
                    {
                        establishedAt = _options.UtcNow();
                        if (!token.IsCancellationRequested) _options.SetStatus(HaLinkStatus.Connected, HaLinkFailure.None, standby);
                    }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _options.Log?.Invoke("Home Assistant link failed unexpectedly: HRESULT=0x" + ex.HResult.ToString("X8") + ".");
                    failure = HaLinkFailure.Network;
                }
                finally
                {
                    lock (_sync) if (_current == connection) _current = null;
                    connection.Dispose();
                }

                if (token.IsCancellationRequested) return;
                var connectedFor = establishedAt == null ? TimeSpan.Zero : _options.UtcNow() - establishedAt.Value;
                _options.Log?.Invoke("Home Assistant link closed; reason=" + failure + ", connectedSeconds=" + (int)connectedFor.TotalSeconds + ".");
                if (!HaLinkPolicy.ShouldRetry(failure))
                {
                    _options.SetStatus(HaLinkPolicy.StatusAfter(failure), failure, null);
                    return;
                }

                _options.SetStatus(HaLinkStatus.Waiting, failure, null);
                var delay = backoff.Next(failure, connectedFor, _options.Jitter());
                Task retryNow;
                lock (_sync) retryNow = _retryNow.Task;
                Task wait;
                try { wait = _options.Delay(delay, token); }
                catch (OperationCanceledException) { return; }
                await Task.WhenAny(wait, retryNow).ConfigureAwait(false);
            }
        }

        private static TaskCompletionSource<bool> NewSignal()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
