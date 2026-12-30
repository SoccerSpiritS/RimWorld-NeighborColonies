using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    }

    /// <summary>The colony files, both hand-placed and from the server. A file is only read again after it has changed.</summary>
    public static class NeighborFiles
    {
        private class Known
        {
            public FileInfo File;
            public bool Shared;
            public string Author, Code;
            public Snapshot Header;
            public int People, Others;
            public string Error;
            public NeighborInfo Info;
        }

        private static readonly Dictionary<string, Known> cache = new Dictionary<string, Known>();

        /// <summary>Newest first. If the same colony is there twice, only its newest file counts.</summary>
        public static List<NeighborInfo> All()
        {
            var files = Files(SnapshotFiles.Folder, false).Concat(Files(SnapshotFiles.SharedFolder, true)).ToList();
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
            return all.GroupBy(i => i.Readable ? i.Id : i.Path).Select(g => g.First()).ToList();
        }

        private static IEnumerable<Known> Files(string folder, bool shared) =>
            new DirectoryInfo(folder).GetFiles("*" + SnapshotFiles.Extension).Select(f => new Known { File = f, Shared = shared }).Where(IsWanted);

        private static bool IsWanted(Known k)
        {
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
                Title = OneLine(s.Faction) + " - " + OneLine(s.Colony),
                Details = k.Shared ? (k.Code == null ? "NC_FromServer" : "NC_ShareUnlisted").Translate() + " · " + details : details,
                Longitude = s.Longitude,
                Latitude = s.Latitude,
                SavedAt = s.SavedAt,
                Readable = true
            };
        }
        /// <summary>Names come from other people's files. The game reports blank lines in inspect texts as errors.</summary>
        private static string OneLine(string text)
        {
            text = string.Join(" ", (text ?? "").StripTags().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length == 0 ? "?" : text.Length > 60 ? text.Substring(0, 60) : text;
        }
    }

    /// <summary>A neighbor on the world map. Its def is not saved: the files are the only source of what is shown.</summary>
    [StaticConstructorOnStartup]
    public class NeighborSettlement : WorldObject
    {
        private static readonly Texture2D HideIcon = ContentFinder<Texture2D>.Get("UI/Designators/Cancel");

        public NeighborInfo Info;

        public override string Label => Info?.Title ?? base.Label;

        public override string GetInspectString() => Info?.Details ?? "";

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
        }
    }

    /// <summary>Puts the neighbors on the world map and remembers where each one stands in this world.</summary>
    public class NeighborWorldComponent : WorldComponent
    {
        private string id;
        private Dictionary<string, int> tiles = new Dictionary<string, int>();
        private bool synced;
        private volatile bool saved;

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
            if (tiles == null) tiles = new Dictionary<string, int>();
        }

        public override void WorldComponentUpdate()
        {
            if (Current.ProgramState != ProgramState.Playing) return;
            if (!synced)
            {
                synced = true;
                Sync();
                saved = true;
                if (NeighborMod.Settings.Share == Visibility.Undecided) NeighborMod.AskVisibility();
            }
            if (saved)
            {
                saved = false;
                Sharing.GameLoadedOrSaved();
            }
            Sharing.Update();
        }

        public NeighborSettlement OnMap(string neighborId) =>
            Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().FirstOrDefault(n => n.Info?.Id == neighborId);

        /// <summary>Makes the world map match the files.</summary>
        public void Sync()
        {
            try
            {
                List<NeighborInfo> wanted = NeighborFiles.All().Where(n => n.Readable && n.World != Id)
                    .OrderBy(n => n.Id, StringComparer.Ordinal).ToList();
                foreach (NeighborSettlement old in Find.WorldObjects.AllWorldObjects.OfType<NeighborSettlement>().ToList())
                {
                    NeighborInfo info = wanted.FirstOrDefault(n => n.Id == old.Info?.Id);
                    if (info == null) old.Destroy();
                    else old.Info = info;
                }
                foreach (NeighborInfo info in wanted.Where(n => OnMap(n.Id) == null)) Place(info);
            }
            catch (Exception e)
            {
                Log.Error("[NeighborColonies] Could not update the world map: " + e);
            }
        }

        private void Place(NeighborInfo info)
        {
            if (!tiles.TryGetValue(info.Id, out int tile) || tile < 0 || tile >= world.grid.Surface.TilesCount || !IsFree(tile))
            {
                tile = FindTile(info);
                if (tile < 0) return;
                tiles[info.Id] = tile;
            }
            var neighbor = (NeighborSettlement)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("NC_NeighborSettlement"));
            neighbor.Info = info;
            neighbor.Tile = new PlanetTile(tile, world.grid.Surface);
            Find.WorldObjects.Add(neighbor);
        }

        /// <summary>The free tile closest to where the colony stands on its own planet.</summary>
        private int FindTile(NeighborInfo info)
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
                if (closeness > closest && IsFree(i))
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