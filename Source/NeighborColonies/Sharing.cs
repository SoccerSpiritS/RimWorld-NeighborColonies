using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace NeighborColonies
{
    /// <summary>Decides when to talk to the server. One request sequence runs at a time, in the background.</summary>
    public static class Sharing
    {
        private static readonly TimeSpan RefreshPause = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan RefreshPauseByHand = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan UploadPause = TimeSpan.FromMinutes(30);

        private static readonly Queue<Action> waiting = new Queue<Action>();
        private static readonly Dictionary<string, DateTime> lastUpload = new Dictionary<string, DateTime>();
        private static DateTime lastRefresh;
        private static Task running;
        private static Action<Task> whenDone;

        private static NeighborSettings Settings => NeighborMod.Settings;

        public static string Status { get; private set; } = "";
        /// <summary>Goes up when the files may have changed.</summary>
        public static int Version { get; private set; }
        public static bool Busy => running != null || waiting.Count > 0;

        /// <summary>Called every frame while a game or the settings are open.</summary>
        public static void Update()
        {
            if (running != null)
            {
                if (!running.IsCompleted) return;
                Task done = running;
                running = null;
                try
                {
                    whenDone(done);
                }
                catch (Exception e)
                {
                    Log.Error("[NeighborColonies] " + e);
                }
            }
            if (running == null && waiting.Count > 0) waiting.Dequeue()();
        }

        /// <summary>A loaded or saved game is a good moment: the colony on the server then matches a save.</summary>
        public static void GameLoadedOrSaved()
        {
            RequestRefresh(false);
            TakeDownPending();
            ShareHome(false);
        }

        public static void RequestRefresh(bool byHand)
        {
            if (DateTime.UtcNow - lastRefresh < (byHand ? RefreshPauseByHand : RefreshPause)) return;
            RefreshNow();
        }

        public static void RefreshNow()
        {
            lastRefresh = DateTime.UtcNow;
            waiting.Enqueue(() =>
            {
                var request = new SharingClient.RefreshRequest
                {
                    Folder = SnapshotFiles.SharedFolder,
                    OwnAuthor = SharingClient.AuthorOf(Settings.OwnerKey),
                    Public = Settings.Receive,
                    MaxPublic = Settings.MaxPublic,
                    Codes = Settings.Codes.ToList(),
                    Blocked = Settings.Blocked.Select(b => b.Author).ToHashSet(),
                    Followed = Settings.Followed.Select(f => f.Author).ToHashSet()
                };
                Start(Task.Run(() => SharingClient.Refresh(request)), task =>
                {
                    var result = ((Task<SharingClient.RefreshResult>)task).Result;
                    foreach (string problem in result.Problems) Log.Warning("[NeighborColonies] " + problem);
                    Status = "NC_ServerChecked".Translate(DateTime.Now.ToString("HH:mm"), result.Total);
                    if (result.UnknownCodes > 0) Status += " " + "NC_ServerUnknownCodes".Translate(result.UnknownCodes);
                    if (result.Problems.Count > 0) Status += " " + "NC_ServerSkipped".Translate(result.Problems.Count);
                    FilesChanged();
                });
            });
        }

        /// <summary>
        /// Everyone shares one colony: the one the player picked, otherwise the one that is already online, otherwise the largest.
        /// If that one was a gravship, it stays the shared one wherever it lands. Null while it is under way.
        /// </summary>
        public static Map SharedHome()
        {
            List<Map> homes = Homes();
            Map home = homes.FirstOrDefault(m => Exporter.IdOf(m) == Settings.Chosen)
                ?? homes.FirstOrDefault(m => Settings.Online.ContainsKey(Exporter.IdOf(m)));
            // With a grav anchor, the place the ship has left stays behind as a map.
            if (Settings.Ship != null && (home == null || ShipOf(home) != Settings.Ship && home.mapPawns.FreeColonistsSpawnedCount == 0))
            {
                Map landed = homes.FirstOrDefault(m => ShipOf(m) == Settings.Ship);
                if (landed != null) return landed;
                if (Current.ProgramState == ProgramState.Playing
                    && Find.WorldObjects.AllWorldObjects.OfType<Gravship>().Any(g => ShipId(g.Engine) == Settings.Ship)) return null;
            }
            return home ?? homes.OrderByDescending(m => m.mapPawns.FreeColonistsSpawnedCount).FirstOrDefault();
        }

        public static string ShipOf(Map map) => ThingDefOf.GravEngine == null ? null : ShipId(map.listerThings.ThingsOfDef(ThingDefOf.GravEngine).FirstOrDefault());

        private static string ShipId(Thing engine) => engine == null ? null : NeighborWorldComponent.Instance.Id + ":" + engine.thingIDNumber;

        public static void Choose(Map map)
        {
            Settings.Chosen = Exporter.IdOf(map);
            Settings.Write();
            ShareHome(true);
        }

        /// <summary>Uploads the player's colony, unless <paramref name="now"/>, at most every 30 minutes.</summary>
        public static void ShareHome(bool now)
        {
            if (!Settings.IsSharing || !Settings.HasAgreed) return;
            Map map = SharedHome();
            if (map != null)
            {
                string id = Exporter.IdOf(map);
                // In a new game nobody has landed yet, and an empty map is no colony to look at.
                if (!now && map.mapPawns.FreeColonistsSpawnedCount == 0) return;
                if (!now && lastUpload.TryGetValue(id, out DateTime last) && DateTime.UtcNow - last < UploadPause) return;
                waiting.Enqueue(() =>
                {
                    // Everything may have changed while this was waiting.
                    if (!Settings.IsSharing || SharedHome() != map) return;
                    bool unlisted = Settings.Share == Visibility.Unlisted;
                    Snapshot snapshot = Exporter.Capture(map);
                    lastUpload[id] = DateTime.UtcNow;
                    Settings.Ship = ShipOf(map);
                    // Remembered before sending, so that it can be taken down even if the answer gets lost.
                    if (!Settings.Uploaded.Contains(id)) Settings.Uploaded.Add(id);
                    Settings.TakeDown.Remove(id);
                    Settings.Write();
                    string key = Settings.OwnerKey;
                    Start(Task.Run(() => SharingClient.Upload(key, snapshot, unlisted)), task =>
                    {
                        Settings.Online[id] = (unlisted ? Visibility.Unlisted : Visibility.Public) + " " + DateTime.UtcNow.Ticks;
                        // The server has replaced the previous colony. This also covers what it could not see yet.
                        Settings.TakeDown = Settings.Uploaded.Where(other => other != id).ToList();
                        Settings.Write();
                        TakeDownPending();
                        Status = (unlisted ? "NC_SharedUnlisted" : "NC_SharedPublic").Translate(DateTime.Now.ToString("HH:mm"));
                        if (now) Messages.Message(Status, MessageTypeDefOf.TaskCompletion, false);
                    });
                });
            }
        }

        /// <summary>
        /// Colonies of the open game move to the new visibility. Those of other saves are taken down now
        /// and come back with the new visibility when their save is loaded.
        /// </summary>
        public static void SetVisibility(Visibility visibility)
        {
            Settings.Share = visibility;
            Settings.Agree();
            lastUpload.Clear();
            Map home = Settings.IsSharing ? SharedHome() : null;
            string shared = home == null ? null : Exporter.IdOf(home);
            Settings.TakeDown = Settings.Uploaded.Where(id => id != shared).ToList();
            Settings.Write();
            ShareHome(true);
            TakeDownPending();
        }

        private static void TakeDownPending()
        {
            foreach (string id in Settings.TakeDown.ToList())
            {
                waiting.Enqueue(() =>
                {
                    if (!Settings.TakeDown.Contains(id)) return;
                    string key = Settings.OwnerKey;
                    Start(Task.Run(() => SharingClient.Delete(key, id)), task =>
                    {
                        Settings.TakeDown.Remove(id);
                        Settings.Uploaded.Remove(id);
                        Settings.Online.Remove(id);
                        Settings.Write();
                        if (Settings.TakeDown.Count == 0) Status = "NC_TakenDown".Translate();
                    });
                });
            }
        }

        /// <summary>Returns a message for the player if the text is not a usable code.</summary>
        public static string AddCode(string text)
        {
            string code = (text ?? "").Trim().ToLowerInvariant();
            if (!SharingClient.IsCode(code)) return "NC_CodeBad".Translate();
            if (SharingClient.CodeOf(Settings.OwnerKey) == code) return "NC_CodeOwn".Translate();
            if (!Settings.Codes.Contains(code))
            {
                Settings.Codes.Add(code);
                Settings.Write();
            }
            RefreshNow();
            return null;
        }

        public static void RemoveCode(string code)
        {
            Settings.Codes.Remove(code);
            Settings.Write();
            DeleteFiles((_, fileCode) => fileCode == code);
        }

        public static void ConfirmBlock(NeighborInfo info, Action blocked = null)
        {
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(Names.With("NC_BlockConfirm", info.Title, info.Author), () =>
            {
                blocked?.Invoke();
                Block(info.Author, info.Title);
            }, true));
        }

        public static void Block(string author, string name)
        {
            if (author == null || Settings.IsBlocked(author)) return;
            Settings.Followed.RemoveAll(f => f.Author == author);
            Settings.Blocked.Add(new KnownAuthor { Author = author, Name = name });
            Settings.Write();
            DeleteFiles((fileAuthor, _) => fileAuthor == author);
        }

        public static void Unblock(string author)
        {
            Settings.Blocked.RemoveAll(b => b.Author == author);
            Settings.Write();
            RefreshNow();
        }

        private static void DeleteFiles(Func<string, string, bool> matches)
        {
            foreach (string path in Directory.GetFiles(SnapshotFiles.SharedFolder))
            {
                if (!SharingClient.TryReadName(Path.GetFileName(path), out string author, out string code) || !matches(author, code)) continue;
                try
                {
                    File.Delete(path);
                }
                catch (IOException e)
                {
                    // Blocked files are not shown anyway, and the next refresh deletes them.
                    Log.Warning("[NeighborColonies] " + e.Message);
                }
            }
            FilesChanged();
        }

        public static void FilesChanged()
        {
            Version++;
            if (Current.ProgramState == ProgramState.Playing) NeighborWorldComponent.Instance.Sync();
        }

        /// <summary>
        /// Whether a colony of the player is on the server, going by what the server confirmed and not by the settings:
        /// a change that did not get through must not look as if it had.
        /// </summary>
        public static string StateOf(string id, out bool online)
        {
            online = false;
            string wanted = NeighborMod.Label(Settings.Share);
            if (Settings.Online.TryGetValue(id, out string record))
            {
                string[] parts = record.Split(' ');
                if (parts.Length == 2 && Enum.TryParse(parts[0], out Visibility visibility) && long.TryParse(parts[1], out long ticks)
                    && ticks > 0 && ticks <= DateTime.MaxValue.Ticks && DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) < TimeSpan.FromDays(60))
                {
                    online = true;
                    string state = "NC_OwnOnline".Translate(NeighborMod.Label(visibility), new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                    return visibility == Settings.Share ? state : state + " · " + "NC_OwnChanging".Translate(wanted);
                }
            }
            if (Settings.IsSharing)
            {
                Map home = SharedHome();
                return home != null && Exporter.IdOf(home) == id ? "NC_OwnWaiting".Translate(wanted) : "NC_OwnOther".Translate();
            }
            // An upload whose answer got lost may be there all the same.
            return (Settings.Uploaded.Contains(id) ? "NC_OwnRemoving" : "NC_OwnOffline").Translate();
        }

        public static List<Map> Homes() => Current.ProgramState != ProgramState.Playing
            ? new List<Map>() : Find.Maps.Where(m => m.IsPlayerHome && !m.IsPocketMap).ToList();

        private static void Start(Task task, Action<Task> success)
        {
            Status = "NC_ServerBusy".Translate();
            running = task;
            whenDone = done =>
            {
                if (!done.IsFaulted)
                {
                    success(done);
                    return;
                }
                Exception e = done.Exception.GetBaseException();
                Log.Warning("[NeighborColonies] Server: " + e.Message);
                Status = Explain(e);
            };
        }

        private static string Explain(Exception e)
        {
            switch ((e as ServerException)?.Status)
            {
                case HttpStatusCode.Forbidden: return "NC_ServerOwner".Translate();
                case HttpStatusCode.Conflict: return "NC_ServerFull".Translate();
                case HttpStatusCode.TooManyRequests: return "NC_ServerTooFast".Translate();
                default: return "NC_ServerFailed".Translate(e.Message);
            }
        }
    }
}
