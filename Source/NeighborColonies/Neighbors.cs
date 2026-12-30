using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace NeighborColonies
{
    /// <summary>What the list and the world map need to know about one colony file.</summary>
    public class NeighborInfo
    {
        public string Path;
        public string Id;
        public string World;
        /// <summary>Set for colonies from the server.</summary>
        public string Author;
        /// <summary>Set for unlisted colonies from the server.</summary>
        public string Code;
        public string Title;
        public string Details;
        public float? Longitude;
        public float? Latitude;
        public DateTime SavedAt;
        public bool Readable;
        /// <summary>The same neighbor, also after moving: people share one colony, and a gravship gets a new map wherever it lands.</summary>
        public string Key => Author ?? Id;
        /// <summary>Kept by the player as it was. Never changes and is not on the world map.</summary>
        public bool Kept;
        public bool Own;

        public bool Favorite => Kept || NeighborMod.Settings.IsFollowed(Author);
        /// <summary>Followed people are always there, and so is what the player added, unless the settings say otherwise.</summary>
        public bool ComesAndGoes => !Favorite && NeighborMod.Settings.AwayDays > 0
            && (Author != null && Code == null || NeighborMod.Settings.AddedComeAndGo);
        public string Line
        {
            get
            {
                if (!Kept && Favorite) return "NC_Followed".Translate() + " · " + Details;
                if (!ComesAndGoes || !NeighborWorldComponent.Instance.TryGetStay(this, out bool away, out int days)) return Details;
                return (away ? "NC_ReturnsIn" : "NC_LeavesIn").Translate(days) + " · " + Details;
            }
        }
    }

    public static class Names
    {
        /// <summary>The names the owner gave, one after the other.</summary>
        public static string Title(Snapshot s) => Title(s.Faction, s.Colony);
        public static string Title(string faction, string colony) => OneLine(faction) + " " + OneLine(colony);
        public static string Own(string title) => "NC_Own".Translate() + " " + title;

        /// <summary>Puts names into a text as they are. Translate with arguments would change their first letter.</summary>
        public static string With(string key, params string[] names) =>
            Regex.Replace(key.Translate().ToString(), "\\{(\\d)\\}", m => int.Parse(m.Groups[1].Value) is int i && i < names.Length ? names[i] : m.Value);

        /// <summary>Names come from other people's files. The game reports blank lines in inspect texts as errors.</summary>
        public static string OneLine(string text)
        {
            text = string.Join(" ", (text ?? "").StripTags().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length == 0 ? "?" : text.Length > 60 ? text.Substring(0, 60) : text;
        }
    }

    /// <summary>The colony files, both hand-placed and from the server. A file is only read again after it has changed.</summary>
    public static class NeighborFiles
    {
        private class Known
        {
            public FileInfo File;
            public bool Shared, Kept;
            public string Author, Code;
            public Snapshot Header;
            public int People, Others;
            public string Error;
            public NeighborInfo Info;
        }

        private static readonly Dictionary<string, Known> cache = new Dictionary<string, Known>();

        /// <summary>Favorites first, then newest first. If the same colony is there twice, only its newest file counts.</summary>
        public static List<NeighborInfo> All()
        {
            var files = Files(SnapshotFiles.Folder, false).Concat(Files(SnapshotFiles.SharedFolder, true))
                .Concat(Files(SnapshotFiles.KeptFolder, false, true)).ToList();
            List<Known> changed = files.Where(k => !cache.TryGetValue(k.File.FullName, out Known old)
                || old.File.LastWriteTimeUtc != k.File.LastWriteTimeUtc || old.File.Length != k.File.Length).ToList();
            // Unpacking takes a while with many neighbors. Translating has to stay on the main thread.
            Parallel.ForEach(changed, Load);
            foreach (Known k in changed)
            {
                k.Info = Describe(k);
                k.Header = null;
                cache[k.File.FullName] = k;
            }
            List<NeighborInfo> all = files.Select(k => cache[k.File.FullName].Info).OrderByDescending(i => i.SavedAt).ToList();
            // Files of the player's own colonies are for sending to others. In the list they would look like something online.
            all.RemoveAll(i => i.Readable && !i.Kept && NeighborMod.Settings.IsOwnWorld(i.World));
            foreach (NeighborInfo i in all.Where(i => i.Kept && !i.Own && NeighborMod.Settings.IsOwnWorld(i.World)))
            {
                i.Own = true;
                i.Title = Names.Own(i.Title);
            }
            // One colony per person: the older one is where they were before.
            return all.GroupBy(i => i.Readable && !i.Kept ? i.Key : i.Path).Select(g => g.First())
                .GroupBy(i => i.Readable && !i.Kept ? i.Id : i.Path).Select(g => g.First()).OrderByDescending(i => i.Favorite).ToList();
        }

        private static IEnumerable<Known> Files(string folder, bool shared, bool kept = false) =>
            new DirectoryInfo(folder).GetFiles("*" + SnapshotFiles.Extension).Select(f => new Known { File = f, Shared = shared, Kept = kept }).Where(IsWanted);

        /// <summary>Files from the server go away by themselves or by blocking. Those in the folder of the player only go this way.</summary>
        public static void ConfirmDelete(NeighborInfo info)
        {
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(Names.With("NC_FileDeleteConfirm", info.Title, info.Details), () => Delete(info), true));
        }

        public static void Delete(NeighborInfo info)
        {
            try
            {
                File.Delete(info.Path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Log.Warning("[NeighborColonies] " + e.Message);
                Messages.Message("NC_FileDeleteFailed".Translate(), MessageTypeDefOf.RejectInput, false);
            }
            Sharing.FilesChanged();
        }

        private static bool IsWanted(Known k)
        {
            if (k.Kept) return Favorites.TryReadName(k.File.Name, out k.Author) && !NeighborMod.Settings.IsBlocked(k.Author);
            if (!k.Shared) return true;
            // A refresh that was already running may have saved something that has been hidden since.
            return SharingClient.TryReadName(k.File.Name, out k.Author, out k.Code) && !NeighborMod.Settings.IsBlocked(k.Author)
                && (k.Code == null || NeighborMod.Settings.Codes.Contains(k.Code));
        }

        private static void Load(Known k)
        {
            try
            {
                Snapshot s = SnapshotFiles.Read(k.File.FullName);
                k.People = s.Pawns.Count(p => p != null && p.Humanlike);
                k.Others = s.Pawns.Count - k.People;
                s.Things = null;
                s.Pawns = null;
                k.Header = s;
            }
            catch (Exception e)
            {
                k.Error = e.Message;
            }
        }

        private static NeighborInfo Describe(Known k)
        {
            string path = k.File.FullName;
            if (k.Error != null)
            {
                Log.Warning("[NeighborColonies] " + k.File.Name + ": " + k.Error);
                return new NeighborInfo { Path = path, Title = "NC_BadFile".Translate(k.File.Name), Details = k.Error, SavedAt = k.File.LastWriteTimeUtc };
            }
            Snapshot s = k.Header;
            string biome = Vanilla.Find<BiomeDef>(s.Biome)?.LabelCap.ToString() ?? "?";
            string details = "NC_Details".Translate(biome, k.People, k.Others, s.SizeX, s.SizeZ, s.SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            return new NeighborInfo
            {
                Path = path,
                // Files from the first version have no id.
                Id = string.IsNullOrEmpty(s.Id) ? k.File.Name : s.Id,
                World = s.World,
                Author = k.Author,
                Code = k.Code,
                Title = Names.Title(s),
                Kept = k.Kept,
                Details = k.Kept ? "NC_Kept".Translate() + " · " + details : k.Shared ? (k.Code == null ? "NC_FromServer" : "NC_ShareUnlisted").Translate() + " · " + details : details,
                Longitude = s.Longitude,
                Latitude = s.Latitude,
                SavedAt = s.SavedAt,
                Readable = true
            };
        }
    }

    /// <summary>A neighbor on the world map. Its def is not saved: the files are the only source of what is shown.</summary>
    [StaticConstructorOnStartup]
    public class NeighborSettlement : WorldObject
    {
        private static readonly Texture2D HideIcon = ContentFinder<Texture2D>.Get("UI/Designators/Cancel");

        public NeighborInfo Info;

        public override string Label => Info?.Title ?? base.Label;

        public override string GetInspectString() => Info?.Line ?? "";

        public override IEnumerable<Gizmo> GetGizmos()
        {
            foreach (Gizmo gizmo in base.GetGizmos()) yield return gizmo;
            var visit = new Command_Action
            {
                defaultLabel = "NC_Visit".Translate(),
                defaultDesc = "NC_VisitDesc".Translate(),
                icon = def.ExpandingIconTexture,
                action = () => Visit.Open(Info)
            };
            if (Visit.Active || Find.CurrentMap == null) visit.Disable("NC_NeedHome".Translate());
            yield return visit;
            if (Info?.Author != null)
            {
                yield return new Command_Action
                {
                    defaultLabel = "NC_Hide".Translate(),
                    defaultDesc = "NC_HideDesc".Translate(),
                    icon = HideIcon,
                    action = () => Sharing.ConfirmBlock(Info)
                };
            }
            else if (Info != null)
            {
                yield return new Command_Action
                {
                    defaultLabel = "NC_FileDelete".Translate(),
                    defaultDesc = "NC_FileDeleteDesc".Translate(),
                    icon = HideIcon,
                    action = () => NeighborFiles.ConfirmDelete(Info)
                };
            }
        }
    }

    /// <summary>Puts the neighbors on the world map and remembers where each one stands in this world.</summary>
    public class NeighborWorldComponent : WorldComponent
    {
        private string id;
        private Dictionary<string, int> tiles = new Dictionary<string, int>();
        /// <summary>When each neighbor arrived or left. The end is not stored, so that changed settings apply at once.</summary>
        private Dictionary<string, int> began = new Dictionary<string, int>();
        private HashSet<string> away = new HashSet<string>();
        private HashSet<int> homes = new HashSet<int>();
        private int nextSync = int.MaxValue;
        private bool synced;
        private volatile bool saved;
#if SELFTEST
        public static int TestTicks;
        public void TestForget()
        {
            began.Clear();
            away.Clear();
        }
        private static int Now => Find.TickManager.TicksGame + TestTicks;
#else
        private static int Now => Find.TickManager.TicksGame;
#endif

        public NeighborWorldComponent(World world) : base(world) { }

        public static NeighborWorldComponent Instance => Find.World.GetComponent<NeighborWorldComponent>();

        /// <summary>Tells this game's own colonies apart from everyone else's.</summary>
        public string Id => id ?? (id = Guid.NewGuid().ToString("N"));

        public override void ExposeData()
        {
            base.ExposeData();
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                _ = Id;
                saved = true;
            }
            Scribe_Values.Look(ref id, "id");
            Scribe_Collections.Look(ref tiles, "tiles", LookMode.Value, LookMode.Value);
            Scribe_Collections.Look(ref began, "began", LookMode.Value, LookMode.Value);
            Scribe_Collections.Look(ref away, "away", LookMode.Value);
            if (tiles == null) tiles = new Dictionary<string, int>();
            if (began == null) began = new Dictionary<string, int>();
            if (away == null) away = new HashSet<string>();
        }

        public override void WorldComponentUpdate()
        {
            if (Current.ProgramState != ProgramState.Playing) return;
            if (!synced)
            {
                synced = true;
                NeighborMod.Settings.RememberWorld(Id);
                Sync();
                saved = true;
                if (NeighborMod.Settings.Share == Visibility.Undecided || NeighborMod.Settings.IsSharing && !NeighborMod.Settings.HasAgreed) NeighborMod.AskVisibility();
            }
            if (saved)
            {
                saved = false;
                Sharing.GameLoadedOrSaved();
            }
            Sharing.Update();
        }

        public override void WorldComponentTick()
        {
            // Goes through the version, so that an open list notices as well.
            if (Now >= nextSync) Sharing.FilesChanged();
            if (Find.TickManager.TicksGame % GenDate.TicksPerHour == 0) MakeRoom();
        }

        /// <summary>Neighbors give way when the player settles next to them.</summary>
        public void MakeRoom()
        {
            if (!Homes().ToHashSet().SetEquals(homes)) Sync();
        }

        private IEnumerable<int> Homes() => Find.WorldObjects.AllWorldObjects
            .Where(o => o is MapParent && o.Faction != null && o.Faction == Faction.OfPlayerSilentFail && o.Tile.Valid && o.Tile.Layer == world.grid.Surface)
            .Select(o => o.Tile.tileId);

        public bool IsAway(NeighborInfo info) => info.ComesAndGoes && away.Contains(info.Key);

        public bool TryGetStay(NeighborInfo info, out bool isAway, out int days)
        {
            isAway = away.Contains(info.Key);
            days = began.TryGetValue(info.Key, out int start)
                ? Mathf.Max(1, Mathf.CeilToInt((start + Length(isAway) - Now) / (float)GenDate.TicksPerDay)) : 0;
            return days > 0;
        }

        private static int Length(bool isAway) =>
            (isAway ? NeighborMod.Settings.AwayDays : NeighborMod.Settings.StayDays) * GenDate.TicksPerDay;

        /// <summary>Brings the stay of a colony up to date and says whether it is here now.</summary>
        private bool IsHere(NeighborInfo info)
        {
            if (!info.ComesAndGoes)
            {
                began.Remove(info.Key);
                away.Remove(info.Key);
                return true;
            }
            if (!began.TryGetValue(info.Key, out int start))
            {
                // New ones are here at once. The first stay is shortened by chance, so that they do not all leave together.
                int seed = (int)((uint)GenText.StableStringHash(Id + info.Key) % 1000u);
                start = Now - (int)(Length(false) * 2L / 3 * seed / 1000);
                away.Remove(info.Key);
            }
            bool wasAway = away.Contains(info.Key), isAway = wasAway;
            while (start + Length(isAway) <= Now)
            {
                start += Length(isAway);
                isAway = !isAway;
            }
            if (isAway) away.Add(info.Key);
            else away.Remove(info.Key);
            began[info.Key] = start;
            nextSync = Math.Min(nextSync, start + Length(isAway));
            if (wasAway && !isAway && NeighborMod.Settings.Announce)
                Messages.Message(Names.With("NC_Returned", info.Title), MessageTypeDefOf.SilentInput, false);
            return !isAway;
        }

        public NeighborSettlement OnMap(string neighborId) =>
            Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().FirstOrDefault(n => n.Info?.Id == neighborId);

        /// <summary>Makes the world map match the files.</summary>
        public void Sync()
        {
            try
            {
                nextSync = int.MaxValue;
                homes = Homes().ToHashSet();
                List<NeighborInfo> known = NeighborFiles.All().Where(n => n.Readable && !n.Kept && n.World != Id)
                    .OrderBy(n => n.Id, StringComparer.Ordinal).ToList();
                List<NeighborInfo> wanted = known.Where(IsHere).ToList();
                foreach (NeighborSettlement old in Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().ToList())
                {
                    NeighborInfo info = wanted.FirstOrDefault(n => n.Id == old.Info?.Id);
                    // Everyone who is known keeps their place, even while away.
                    if (info == null || old.Tile.tileId != tiles.GetValueOrDefault(info.Id, -1) || IsCrowded(old.Tile.tileId, Taken(info, known))) old.Destroy();
                    else old.Info = info;
                }
                foreach (NeighborInfo info in wanted.Where(n => OnMap(n.Id) == null)) Place(info, Taken(info, known));
            }
            catch (Exception e)
            {
                Log.Error("[NeighborColonies] Could not update the world map: " + e);
            }
        }

        private List<int> Taken(NeighborInfo info, List<NeighborInfo> known) => known
            .Where(n => n.Id != info.Id && tiles.ContainsKey(n.Id)).Select(n => tiles[n.Id]).Where(IsTile).Concat(homes).ToList();

        private bool IsTile(int tile) => tile >= 0 && tile < world.grid.Surface.TilesCount;

        private bool IsCrowded(int tile, List<int> taken)
        {
            var here = new PlanetTile(tile, world.grid.Surface);
            return taken.Any(t => world.grid.ApproxDistanceInTiles(here, new PlanetTile(t, world.grid.Surface)) < NeighborMod.Settings.MinDistance);
        }

        private void Place(NeighborInfo info, List<int> taken)
        {
            if (!tiles.TryGetValue(info.Id, out int tile) || !IsTile(tile) || !IsFree(tile) || IsCrowded(tile, taken))
            {
                tile = FindTile(info, taken);
                if (tile < 0) return;
                tiles[info.Id] = tile;
            }
            var neighbor = (NeighborSettlement)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("NC_NeighborSettlement"));
            neighbor.Info = info;
            neighbor.Tile = new PlanetTile(tile, world.grid.Surface);
            Find.WorldObjects.Add(neighbor);
        }

        /// <summary>The free tile closest to where the colony stands on its own planet.</summary>
        private int FindTile(NeighborInfo info, List<int> taken)
        {
            SurfaceLayer surface = world.grid.Surface;
            Vector3 wanted;
            if (info.Longitude.HasValue && info.Latitude.HasValue)
            {
                wanted = Direction(new Vector2(info.Longitude.Value, info.Latitude.Value));
            }
            else
            {
                int start = (int)((uint)GenText.StableStringHash(info.Id) % (uint)surface.TilesCount);
                wanted = Direction(surface.LongLatOf(start));
            }
            int best = -1;
            float closest = float.MinValue;
            for (int i = 0; i < surface.TilesCount; i++)
            {
                float closeness = Vector3.Dot(wanted, Direction(surface.LongLatOf(i)));
                if (closeness > closest && !IsCrowded(i, taken) && IsFree(i))
                {
                    closest = closeness;
                    best = i;
                }
            }
            return best;
        }

        private bool IsFree(int tile)
        {
            var planetTile = new PlanetTile(tile, world.grid.Surface);
            return !Find.WorldObjects.AnyWorldObjectAt(planetTile) && TileFinder.IsValidTileForNewSettlement(planetTile);
        }

        private static Vector3 Direction(Vector2 longLat)
        {
            float lon = longLat.x * Mathf.Deg2Rad, lat = longLat.y * Mathf.Deg2Rad;
            return new Vector3(Mathf.Cos(lat) * Mathf.Sin(lon), Mathf.Sin(lat), Mathf.Cos(lat) * Mathf.Cos(lon));
        }
    }
}