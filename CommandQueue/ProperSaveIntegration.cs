using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using RoR2;
using UnityEngine;

namespace CommandQueue
{
    // Stores the queue inside each ProperSave save and restores it when that save is continued.
    //
    // ProperSave isn't on NuGet, so its public API (SaveFile.OnGatherSaveData, Loading.OnLoadingStarted/
    // OnLoadingEnded and SaveFile.TryGetModdedData) is bound by reflection instead of a compile-time reference.
    internal static class ProperSaveIntegration
    {
        public const string ProperSaveGuid = "com.KingEnderBrine.ProperSave";

        private const string SaveKey = "NicksCommandQueueFlavour.queue";
        // Written by the ProperSave_CommandQueueExtended addon. Read as a fallback so saves made with it keep their queue.
        private const string AddonSaveKey = "local.ProperSave_CommandQueueExtended.queue";

        [Serializable]
        private class AddonSaveData
        {
            public List<SaveManager.SavedEntry> queue = new List<SaveManager.SavedEntry>();
        }

        private static readonly List<(EventInfo evt, Delegate handler)> subscriptions = new List<(EventInfo, Delegate)>();
        private static MethodInfo tryGetModdedString;

        // Read from the save when loading starts, applied once the run has set up (and cleared) its queues.
        private static SaveManager.SavedQueue pendingRestore;

        public static void Enable()
        {
            if (subscriptions.Count > 0 || !Chainloader.PluginInfos.TryGetValue(ProperSaveGuid, out var info) || !info.Instance)
                return;

            try
            {
                var assembly = info.Instance.GetType().Assembly;
                var saveFileType = assembly.GetType("ProperSave.SaveFile", true);
                var loadingType = assembly.GetType("ProperSave.Loading", true);
                tryGetModdedString = saveFileType.GetMethod("TryGetModdedData", BindingFlags.Public | BindingFlags.Instance)
                    ?.MakeGenericMethod(typeof(string))
                    ?? throw new MissingMethodException("ProperSave.SaveFile", "TryGetModdedData");

                Subscribe(saveFileType, "OnGatherSaveData", nameof(OnGatherSaveData));
                Subscribe(loadingType, "OnLoadingStarted", nameof(OnLoadingStarted));
                Subscribe(loadingType, "OnLoadingEnded", nameof(OnLoadingEnded));
            }
            catch (Exception e)
            {
                Debug.LogError($"[CommandQueue] ProperSave was found but its API has changed, queues won't be saved with runs: {e}");
                Disable();
                return;
            }

            QueueManager.OnRunQueueInit += OnRunQueueInit;
            Debug.Log("[CommandQueue] ProperSave found, queues will be saved with runs.");
        }

        public static void Disable()
        {
            foreach (var (evt, handler) in subscriptions)
                evt.RemoveEventHandler(null, handler);
            subscriptions.Clear();
            QueueManager.OnRunQueueInit -= OnRunQueueInit;
            pendingRestore = null;
        }

        // The loading events pass a ProperSave.SaveFile, which our handlers take as object.
        private static void Subscribe(Type type, string eventName, string handlerName)
        {
            var evt = type.GetEvent(eventName, BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMemberException(type.FullName, eventName);
            var method = typeof(ProperSaveIntegration).GetMethod(handlerName, BindingFlags.NonPublic | BindingFlags.Static);
            var handler = Delegate.CreateDelegate(evt.EventHandlerType, method);
            evt.AddEventHandler(null, handler);
            subscriptions.Add((evt, handler));
        }

        // ProperSave saves on the host at the start of each stage.
        private static void OnGatherSaveData(Dictionary<string, object> data)
        {
            data[SaveKey] = JsonUtility.ToJson(SaveManager.Capture());
        }

        // The save file is read before the run starts, so the queue is held until the run has initialised its queues.
        private static void OnLoadingStarted(object saveFile)
        {
            pendingRestore = null;
            try
            {
                pendingRestore = ReadQueue(saveFile);
                if (pendingRestore == null)
                    Debug.Log("[CommandQueue] This ProperSave save has no stored queue.");
            }
            catch (Exception e)
            {
                Debug.LogError($"[CommandQueue] Could not read the queue stored in the ProperSave save: {e}");
            }
        }

        private static SaveManager.SavedQueue ReadQueue(object saveFile)
        {
            if (saveFile == null)
                return null;

            var json = (string)tryGetModdedString.Invoke(saveFile, new object[] { SaveKey });
            if (!string.IsNullOrEmpty(json))
                return JsonUtility.FromJson<SaveManager.SavedQueue>(json);

            json = (string)tryGetModdedString.Invoke(saveFile, new object[] { AddonSaveKey });
            if (!string.IsNullOrEmpty(json))
                return new SaveManager.SavedQueue { entries = JsonUtility.FromJson<AddonSaveData>(json)?.queue ?? new List<SaveManager.SavedEntry>() };

            return null;
        }

        private static void OnRunQueueInit(Run run)
        {
            RestorePending();
        }

        // Normally the queue was already restored by OnRunQueueInit; this only catches a different hook order.
        private static void OnLoadingEnded(object saveFile)
        {
            if (Run.instance)
                RestorePending();
            pendingRestore = null;
        }

        private static void RestorePending()
        {
            var save = pendingRestore;
            pendingRestore = null;
            if (save == null)
                return;

            var result = SaveManager.Apply(save);
            int skipped = result.unknownItems + result.disabledTierItems;
            var message = $"Restored {result.loadedItems} queued item{(result.loadedItems == 1 ? "" : "s")} from your save";
            if (skipped > 0)
                message += $" ({skipped} skipped: not installed or tier disabled)";
            Debug.Log($"[CommandQueue] {message}.");
            Chat.AddMessage($"<color=#9ad3ff>[CommandQueue]</color> {message}.");
        }
    }
}
