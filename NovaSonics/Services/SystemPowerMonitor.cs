using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NovaSonics.Services
{
    /// <summary>
    /// Monitors both legacy S3 Sleep/Resume (SystemEvents.PowerModeChanged) and
    /// Modern Standby S0ix Suspend/Resume (PowrProf.dll PowerRegisterSuspendResumeNotification).
    /// </summary>
    public sealed class SystemPowerMonitor : IDisposable
    {
        private const uint DEVICE_NOTIFY_CALLBACK = 2;
        private const uint PBT_APMSUSPEND = 0x0004;
        private const uint PBT_APMRESUMESUSPEND = 0x0007;
        private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
        {
            public IntPtr Callback;
            public IntPtr Context;
        }

        [DllImport("powrprof.dll", SetLastError = false)]
        private static extern uint PowerRegisterSuspendResumeNotification(
            uint flags,
            ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
            out IntPtr registrationHandle);

        [DllImport("powrprof.dll", SetLastError = false)]
        private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

        private readonly object _stateLock = new();
        private readonly DeviceNotifyCallbackRoutine _callbackDelegate;
        private IntPtr _registrationHandle = IntPtr.Zero;
        private bool _isSuspended;
        private DateTime _lastResumeUtc = DateTime.MinValue;
        private bool _disposed;

        public event EventHandler? Suspending;
        public event EventHandler? Resumed;

        public SystemPowerMonitor()
        {
            _callbackDelegate = OnPowerNotifyCallback;

            try
            {
                var subscribeParams = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
                {
                    Callback = Marshal.GetFunctionPointerForDelegate(_callbackDelegate),
                    Context = IntPtr.Zero
                };

                uint result = PowerRegisterSuspendResumeNotification(
                    DEVICE_NOTIFY_CALLBACK,
                    ref subscribeParams,
                    out _registrationHandle);

                if (result != 0)
                {
                    _registrationHandle = IntPtr.Zero;
                }
            }
            catch
            {
                _registrationHandle = IntPtr.Zero;
            }

            try
            {
                SystemEvents.PowerModeChanged += OnSystemEventsPowerModeChanged;
            }
            catch { }
        }

        private uint OnPowerNotifyCallback(IntPtr context, uint type, IntPtr setting)
        {
            if (type == PBT_APMSUSPEND)
            {
                RaiseSuspend();
            }
            else if (type == PBT_APMRESUMEAUTOMATIC || type == PBT_APMRESUMESUSPEND)
            {
                RaiseResume();
            }
            return 0;
        }

        private void OnSystemEventsPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                RaiseSuspend();
            }
            else if (e.Mode == PowerModes.Resume)
            {
                RaiseResume();
            }
        }

        private void RaiseSuspend()
        {
            lock (_stateLock)
            {
                if (_disposed || _isSuspended) return;
                _isSuspended = true;
            }

            try { Suspending?.Invoke(this, EventArgs.Empty); } catch { }
        }

        private void RaiseResume()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                var now = DateTime.UtcNow;
                // Deduplicate consecutive PBT_APMRESUMEAUTOMATIC + PBT_APMRESUMESUSPEND + SystemEvents.Resume
                if (!_isSuspended && (now - _lastResumeUtc).TotalMilliseconds < 3000)
                {
                    return;
                }
                _isSuspended = false;
                _lastResumeUtc = now;
            }

            try { Resumed?.Invoke(this, EventArgs.Empty); } catch { }
        }

        public void Dispose()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
            }

            try
            {
                SystemEvents.PowerModeChanged -= OnSystemEventsPowerModeChanged;
            }
            catch { }

            if (_registrationHandle != IntPtr.Zero)
            {
                try { PowerUnregisterSuspendResumeNotification(_registrationHandle); } catch { }
                _registrationHandle = IntPtr.Zero;
            }
        }
    }
}
