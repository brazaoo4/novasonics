using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace NovaSonics.Services
{
    public interface IAudioRoutingService : IDisposable
    {
        void RouteAppToDevice(string processName, string? targetDeviceIdOrName);
        void RouteAppsToDevice(IEnumerable<string> processNames, string? targetDeviceIdOrName);
        void ResetAppToDefault(string processName);
        void ClearAllPersistedEndpoints();
        Task FlushAsync();
    }
}
