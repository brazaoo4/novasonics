using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using NAudio.CoreAudioApi;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    /// <summary>
    /// Shared Core Audio & device collection helpers to eliminate duplicated logic across services and ViewModels.
    /// </summary>
    internal static class CoreAudioHelper
    {
        public static MMDevice? GetDefaultCaptureEndpoint(MMDeviceEnumerator enumerator)
        {
            foreach (var role in new[] { Role.Multimedia, Role.Console, Role.Communications })
            {
                try
                {
                    var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                    if (dev != null) return dev;
                }
                catch { }
            }
            return null;
        }

        public static void SyncDeviceCollection(ObservableCollection<AudioDeviceModel> target, IReadOnlyList<AudioDeviceModel> source)
        {
            for (int i = target.Count - 1; i >= 0; i--)
            {
                var item = target[i];
                if (!source.Any(s => IsSameDevice(s, item)))
                {
                    target.RemoveAt(i);
                }
            }

            for (int i = 0; i < source.Count; i++)
            {
                var s = source[i];
                var existing = target.FirstOrDefault(t => IsSameDevice(t, s));

                if (existing != null)
                {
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

                    int currentIdx = target.IndexOf(existing);
                    if (currentIdx != i && i < target.Count)
                    {
                        target.Move(currentIdx, i);
                    }
                }
                else
                {
                    if (i < target.Count)
                    {
                        target.Insert(i, s);
                    }
                    else
                    {
                        target.Add(s);
                    }
                }
            }
        }

        public static bool IsSameDevice(AudioDeviceModel a, AudioDeviceModel b)
        {
            return (!string.IsNullOrEmpty(a.Id) && !string.IsNullOrEmpty(b.Id) &&
                    string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase)) ||
                   string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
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
