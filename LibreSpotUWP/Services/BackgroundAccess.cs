using System;
using System.Threading.Tasks;
using Windows.ApplicationModel.Background;

namespace LibreSpotUWP.Services
{
    // One background-access request per process, shared by every control channel (Spotify Dealer and
    // Home Assistant link). The first call should come from the UI thread; later callers reuse its
    // result instead of issuing a new request from whatever thread they run on.
    internal static class BackgroundAccess
    {
        private static readonly object Sync = new object();
        private static Task<BackgroundAccessStatus> _request;

        public static Task<BackgroundAccessStatus> RequestOnce()
        {
            lock (Sync)
            {
                if (_request == null || _request.IsFaulted || _request.IsCanceled)
                    _request = BackgroundExecutionManager.RequestAccessAsync().AsTask();
                return _request;
            }
        }
    }
}
