using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NovaSonics.Services.Interop;

namespace NovaSonics.Services
{
    public class AudioRoutingService : IAudioRoutingService
    {
        private readonly Lock _queueLock = new();
        private readonly Queue<(Action? Work, TaskCompletionSource? Barrier)> _workQueue = new();
        private readonly Action<string, string?> _setEndpoint;
        private readonly Action _clearEndpoints;
        private int _resetVersion;
        public int ResetVersion => Volatile.Read(ref _resetVersion);
        private bool _isDraining;
        private volatile bool _disposed;

        public AudioRoutingService() : this(static (name, id) =>
            AudioPolicyConfigInterop.SetEndpointForProcessName(name, id, DataFlow.Render)) { }

        internal AudioRoutingService(Action<string, string?> setEndpoint, Action? clearEndpoints = null)
        {
            _setEndpoint = setEndpoint;
            _clearEndpoints = clearEndpoints ?? (() => AudioPolicyConfigInterop.ClearAllPersistedEndpoints());
        }

        private void EnqueueWork(Action? work, TaskCompletionSource? barrier = null)
        {
            lock (_queueLock)
            {
                if (_disposed)
                {
                    barrier?.TrySetResult();
                    return;
                }
                _workQueue.Enqueue((work, barrier));
                if (_isDraining) return;
                _isDraining = true;
                Task.Run(DrainQueueLoop);
            }
        }

        private void DrainQueueLoop()
        {
            while (true)
            {
                (Action? Work, TaskCompletionSource? Barrier) item;
                lock (_queueLock)
                {
                    if (!_workQueue.TryDequeue(out item))
                    {
                        _isDraining = false;
                        return;
                    }
                }
                try { item.Work?.Invoke(); }
                catch (Exception ex) { App.LogCrash("AudioRoutingService", ex); }
                finally { item.Barrier?.TrySetResult(); }
            }
        }

        private bool TryResolveTargetDeviceId(string? deviceIdOrName, out string? resolvedId)
        {
            if (string.IsNullOrWhiteSpace(deviceIdOrName) ||
                string.Equals(deviceIdOrName, "Default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(deviceIdOrName, "DefaultRenderDevice", StringComparison.OrdinalIgnoreCase))
            {
                resolvedId = null;
                return true; // Valid reset to system default
            }

            if (deviceIdOrName.StartsWith("{0.0.", StringComparison.OrdinalIgnoreCase))
            {
                resolvedId = deviceIdOrName;
                return true;
            }

            if (_disposed)
            {
                resolvedId = null;
                return false;
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                string? matchedId = null;
                foreach (var ep in endpoints)
                {
                    try
                    {
                        if (matchedId == null &&
                            (string.Equals(ep.FriendlyName, deviceIdOrName, StringComparison.OrdinalIgnoreCase) ||
                             ep.FriendlyName.Contains(deviceIdOrName, StringComparison.OrdinalIgnoreCase)))
                        {
                            matchedId = ep.ID;
                        }
                    }
                    catch { }
                    finally
                    {
                        try { ep.Dispose(); } catch { }
                    }
                }
                if (!string.IsNullOrEmpty(matchedId))
                {
                    resolvedId = matchedId;
                    return true;
                }
            }
            catch { }

            resolvedId = null;
            return false;
        }

        public void RouteAppToDevice(string processName, string? targetDeviceIdOrName)
        {
            if (_disposed) return;
            string? cleanProc = AudioPolicyConfigInterop.GetRoutableProcessName(processName);
            if (cleanProc == null) return;

            EnqueueWork(() =>
            {
                if (TryResolveTargetDeviceId(targetDeviceIdOrName, out string? targetDeviceId))
                {
                    _setEndpoint(cleanProc, targetDeviceId);
                }
            });
        }

        public void RouteAppsToDevice(IEnumerable<string> processNames, string? targetDeviceIdOrName)
        {
            if (_disposed || processNames == null) return;
            var distinctProcs = processNames
                .Select(AudioPolicyConfigInterop.GetRoutableProcessName)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctProcs.Count == 0) return;

            EnqueueWork(() =>
            {
                if (TryResolveTargetDeviceId(targetDeviceIdOrName, out string? targetDeviceId))
                {
                    foreach (var p in distinctProcs)
                    {
                        _setEndpoint(p, targetDeviceId);
                    }
                }
            });
        }

        public void ResetAppToDefault(string processName)
        {
            RouteAppToDevice(processName, null);
        }

        public void ClearAllPersistedEndpoints()
        {
            EnqueueWork(() =>
            {
                _clearEndpoints();
                Interlocked.Increment(ref _resetVersion);
            });
        }

        public Task FlushAsync()
        {
            if (_disposed) return Task.CompletedTask;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EnqueueWork(null, tcs);
            return tcs.Task;
        }

        public void Dispose()
        {
            lock (_queueLock)
            {
                _disposed = true;
                while (_workQueue.TryDequeue(out var item)) item.Barrier?.TrySetResult();
            }
            GC.SuppressFinalize(this);
        }
    }
}
