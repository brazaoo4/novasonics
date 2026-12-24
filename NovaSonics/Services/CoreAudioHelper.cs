using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using NAudio.CoreAudioApi;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    /// <summary>
    /// Shared Core Audio & device collection helpers to eliminate duplicated logic across services and ViewModels.
    /// </summary>
    internal static class CoreAudioHelper
    {
        public static MMDevice? GetDefaultRenderEndpoint(MMDeviceEnumerator enumerator) =>
            enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var device) ? device : null;

        public static MMDevice? GetDefaultCaptureEndpoint(MMDeviceEnumerator enumerator)
        {
            ReadOnlySpan<Role> roles = [Role.Multimedia, Role.Console, Role.Communications];
            foreach (var role in roles)
            {
                try
                {
                    if (enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, role, out var device)) return device;
                }
                catch { }
            }
            return null;
        }

        public static void SyncDeviceCollection(ObservableCollection<AudioDeviceModel> target, IReadOnlyList<AudioDeviceModel> source)
        {
            // Preserve row references and selection. Unchanged lists need one
            // identity comparison per row and no searches or temporary collections.
            int i = 0;
            for (int j = 0; j < source.Count; j++)
            {
                var s = source[j];
                if (i >= target.Count || !target[i].Equals(s))
                {
                    int from = target.IndexOf(s);
                    if (from < 0)
                    {
                        target.Insert(i++, s);
                        continue;
                    }
                    if (from < i) continue; // repeated endpoint ID in this snapshot
                    target.Move(from, i);
                }
                var existing = target[i++];
                existing.Id = s.Id;
                existing.Name = s.Name;
                existing.Description = s.Description;
                existing.IsDefault = s.IsDefault;
                existing.IsOnline = s.IsOnline;
                existing.IsExcluded = s.IsExcluded;
                existing.PriorityOrder = s.PriorityOrder;
                existing.IsNextDevice = s.IsNextDevice;
                existing.CanRemove = s.CanRemove;
                existing.AliasNames = s.AliasNames;
            }
            while (target.Count > i) target.RemoveAt(target.Count - 1);
        }

        public static void UpdateNextDeviceBadge(IList<AudioDeviceModel> activePriority)
        {
            for (int i = 0; i < activePriority.Count; i++)
            {
                activePriority[i].IsNextDevice = false;
            }

            if (activePriority.Count == 0) return;

            int currentIdx = -1;
            for (int i = 0; i < activePriority.Count; i++)
            {
                if (activePriority[i].IsDefault)
                {
                    currentIdx = i;
                    break;
                }
            }

            // SwitchNextDevice starts at the first eligible output if the Windows
            // default is offline or excluded. Never badge the current output.
            int nextIdx = (currentIdx + 1) % activePriority.Count;
            if (nextIdx != currentIdx) activePriority[nextIdx].IsNextDevice = true;
        }
    }
}
