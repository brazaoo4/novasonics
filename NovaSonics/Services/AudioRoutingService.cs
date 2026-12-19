using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NovaSonics.Services.Interop;

namespace NovaSonics.Services
{
    public class AudioRoutingService : IAudioRoutingService
    {
        private readonly ConcurrentQueue<Action> _workQueue = new();
        private int _isDraining;
        private volatile bool _disposed;

        private void EnqueueWork(Action work)
        {
            if (_disposed) return;
            _workQueue.Enqueue(work);
            if (Interlocked.CompareExchange(ref _isDraining, 1, 0) == 0)
            {
                Task.Run(DrainQueueLoop);
            }
        }

        private void DrainQueueLoop()
        {
            try
            {
                while (!_disposed && _workQueue.TryDequeue(out var work))
                {
                    try { work(); } catch { }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _isDraining, 0);
                if (!_disposed && !_workQueue.IsEmpty &&
                    Interlocked.CompareExchange(ref _isDraining, 1, 0) == 0)
                {
                    Task.Run(DrainQueueLoop);
                }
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
            if (_disposed || string.IsNullOrWhiteSpace(processName)) return;

            string cleanProc = Path.GetFileNameWithoutExtension(processName);
            if (string.Equals(cleanProc, "SystemSounds", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cleanProc, "audiodg", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            EnqueueWork(() =>
            {
                if (TryResolveTargetDeviceId(targetDeviceIdOrName, out string? targetDeviceId))
                {
                    AudioPolicyConfigInterop.SetApplicationEndpoint(cleanProc, targetDeviceId, DataFlow.Render);
                }
            });
        }

        public void RouteAppsToDevice(IEnumerable<string> processNames, string? targetDeviceIdOrName)
        {
            if (_disposed || processNames == null) return;
            var distinctProcs = processNames
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.GetFileNameWithoutExtension(p))
                .Where(p => !string.Equals(p, "SystemSounds", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p, "audiodg", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctProcs.Count == 0) return;

            EnqueueWork(() =>
            {
                if (TryResolveTargetDeviceId(targetDeviceIdOrName, out string? targetDeviceId))
                {
                    foreach (var p in distinctProcs)
                    {
                        AudioPolicyConfigInterop.SetApplicationEndpoint(p, targetDeviceId, DataFlow.Render);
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
                AudioPolicyConfigInterop.ClearAllPersistedEndpoints();
            });
        }

        public Task FlushAsync()
        {
            if (_disposed) return Task.CompletedTask;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EnqueueWork(() => tcs.TrySetResult());
            return tcs.Task;
        }

        public void Dispose()
        {
            _disposed = true;
            while (_workQueue.TryDequeue(out _)) { }
            GC.SuppressFinalize(this);
        }
    }
}
