using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using RoR2;
using UnityEngine;
using UnityEngine.Networking;
using Path = System.IO.Path;

namespace CommandQueue
{
    // Keeps a multiplayer client's queue across a continued ProperSave run (and a rejoin of the same run).
    //
    // ProperSave only saves and loads on the host, so a client's queue would otherwise be cleared when the
    // run is continued. Clients can't see which run they're in (the seed isn't synced and ProperSave gives
    // a continued run a new id), so they match runs the way ProperSave matches lobbies: the same players,
    // at the same stage. The queue is backed up at the start of each stage, which is when ProperSave saves,
    // so the restored queue lines up with the restored inventory.
    internal static class ClientQueueBackup
    {
        private const int MaxBackups = 30;

        [Serializable]
        private class Backup
        {
            // Sorted ids of every player in the run.
            public string players;
            public int stageClearCount;
            public long savedAt;
            public SaveManager.SavedQueue queue;
        }

        [Serializable]
        private class BackupFileData
        {
            public int version = 1;
            public List<Backup> backups = new List<Backup>();
        }

        private static BackupFileData data;
        private static bool restorePending;

        private static string FilePath => Path.Combine(Paths.ConfigPath, "CommandQueue.clientruns.json");

        public static void Enable()
        {
            QueueManager.OnRunQueueInit += OnRunQueueInit;
            Stage.onStageStartGlobal += OnStageStart;
            Run.onClientGameOverGlobal += OnClientGameOver;
        }

        public static void Disable()
        {
            QueueManager.OnRunQueueInit -= OnRunQueueInit;
            Stage.onStageStartGlobal -= OnStageStart;
            Run.onClientGameOverGlobal -= OnClientGameOver;
            restorePending = false;
        }

        // The host's queue goes in the ProperSave save itself (see ProperSaveIntegration).
        private static bool IsClient => !NetworkServer.active && NetworkClient.active;

        // The run's synced state (players, stage count) isn't reliable yet, so wait for the first stage.
        private static void OnRunQueueInit(Run run)
        {
            restorePending = IsClient;
        }

        private static void OnStageStart(Stage stage)
        {
            if (!IsClient || !Run.instance)
                return;

            try
            {
                var players = PlayersKey();
                int stageClearCount = Run.instance.stageClearCount;
                // On the first stage there's nothing worth keeping, and a new run with the same players would
                // otherwise pick up the last run's queue.
                if (stageClearCount <= 0)
                {
                    restorePending = false;
                    return;
                }

                EnsureLoaded();
                if (restorePending)
                {
                    restorePending = false;
                    TryRestore(players, stageClearCount);
                }
                Store(players, stageClearCount);
            }
            catch (Exception e)
            {
                Debug.LogError($"[CommandQueue] Could not back up the queue for this run: {e}");
            }
        }

        private static void TryRestore(string players, int stageClearCount)
        {
            var backup = data.backups.FirstOrDefault(b => b.players == players && b.stageClearCount == stageClearCount);
            if (backup?.queue == null || QueueManager.mainQueues.Values.Any(q => q.Count > 0))
                return;

            var result = SaveManager.Apply(backup.queue);
            int skipped = result.unknownItems + result.disabledTierItems;
            var message = $"Restored {result.loadedItems} queued item{(result.loadedItems == 1 ? "" : "s")} from the start of this stage";
            if (skipped > 0)
                message += $" ({skipped} skipped: not installed or tier disabled)";
            Debug.Log($"[CommandQueue] {message}.");
            Chat.AddMessage($"<color=#9ad3ff>[CommandQueue]</color> {message}.");
        }

        private static void Store(string players, int stageClearCount)
        {
            data.backups.RemoveAll(b => b.players == players && b.stageClearCount == stageClearCount);
            data.backups.Insert(0, new Backup
            {
                players = players,
                stageClearCount = stageClearCount,
                savedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                queue = SaveManager.Capture()
            });
            if (data.backups.Count > MaxBackups)
                data.backups.RemoveRange(MaxBackups, data.backups.Count - MaxBackups);
            Write();
        }

        // ProperSave deletes the save when the run ends, so its backups won't be needed again.
        private static void OnClientGameOver(Run run, RunReport report)
        {
            if (!IsClient)
                return;
            try
            {
                EnsureLoaded();
                var players = PlayersKey();
                if (data.backups.RemoveAll(b => b.players == players) > 0)
                    Write();
            }
            catch (Exception e)
            {
                Debug.LogError($"[CommandQueue] Could not clear this run's queue backups: {e}");
            }
        }

        private static string PlayersKey()
        {
            return string.Join(",", NetworkUser.readOnlyInstancesList
                .Select(user => user.id)
                .Select(id => $"{id.value}:{id.strValue}:{id.subId}")
                .OrderBy(id => id, StringComparer.Ordinal));
        }

        private static void EnsureLoaded()
        {
            if (data != null)
                return;

            data = new BackupFileData();
            try
            {
                if (File.Exists(FilePath))
                {
                    var parsed = JsonUtility.FromJson<BackupFileData>(File.ReadAllText(FilePath));
                    if (parsed?.backups != null)
                    {
                        parsed.backups.RemoveAll(b => b == null || b.queue == null);
                        data = parsed;
                    }
                }
            }
            catch (Exception e)
            {
                // Only short-lived backups live here, so starting over is fine.
                Debug.LogWarning($"[CommandQueue] Could not read {FilePath} ({e.Message}), starting with no run backups.");
            }
        }

        private static void Write()
        {
            var tempPath = FilePath + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(tempPath, JsonUtility.ToJson(data));
                if (File.Exists(FilePath))
                    File.Delete(FilePath);
                File.Move(tempPath, FilePath);
            }
            catch (Exception e)
            {
                Debug.LogError($"[CommandQueue] Failed to write {FilePath}: {e}");
            }
        }
    }
}
